using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>What OpenStreetMap maps as a roundabout.</summary>
    public enum RoundaboutKind
    {
        /// <summary>A closed ring of junction=roundabout (or junction=circular) ways.</summary>
        Ring,

        /// <summary>highway=mini_roundabout on a junction node: a painted or low island.</summary>
        Mini
    }

    /// <summary>The game's roundabout object sizes, smallest first.</summary>
    public enum RoundaboutSize
    {
        Small,
        Medium,
        Large,
        XL
    }

    /// <summary>What the Roads Layer did with a mapped roundabout.</summary>
    public enum RoundaboutHandling
    {
        /// <summary>The ring was dropped and its approach roads end at one junction at its centre, for the game's roundabout object.</summary>
        Collapsed,

        /// <summary>The ring is built as one-way roads, as mapped (<see cref="RoundaboutSource.Reason"/> says why).</summary>
        KeptAsRing,

        /// <summary>Nothing was built for it (<see cref="RoundaboutSource.Reason"/> says why).</summary>
        Skipped,

        /// <summary>A mini-roundabout: a node on the roads, attached to a planned junction by the Roundabouts Layer.</summary>
        OnNode
    }

    /// <summary>
    /// A planned object the Mod places on a built node of the road network the way the game's object
    /// tool places a node object (cul-de-sacs on road ends, roundabouts on junctions).
    /// </summary>
    public interface IPlannedNodeObject
    {
        /// <summary>The node's endpoint identity in the Roads plan.</summary>
        string Endpoint { get; }

        /// <summary>Where the node is planned, in CS2 metres.</summary>
        RoadPoint Position { get; }

        /// <summary>The object's entry in the Import report.</summary>
        string Feature { get; }

        /// <summary>The planned radius in CS2 metres (turning circle, or the ring's centre line).</summary>
        double RadiusMetres { get; }

        /// <summary>The game's object prefab names to try, best first.</summary>
        IReadOnlyList<string> PrefabCandidates();
    }

    /// <summary>Which prefab the Mod tries next after the game refused a node object.</summary>
    public static class NodeObjectRetry
    {
        /// <summary>
        /// The index of the next candidate after <paramref name="refused"/>, or -1 when none is left.
        /// Once a candidate overlapped something, candidates whose island is no smaller are skipped:
        /// a bigger object overlaps the same thing (in San Diego and Davis on 2026-11-14 no
        /// cul-de-sac was ever placed Large after Small overlapped). A candidate whose island size
        /// is not known is tried.
        /// </summary>
        public static int NextCandidate(IReadOnlyList<string> candidates, int refused, bool overlapped, IReadOnlyDictionary<string, float> islandRadius)
        {
            if (candidates == null) throw new ArgumentNullException(nameof(candidates));
            if (islandRadius == null) throw new ArgumentNullException(nameof(islandRadius));
            bool known = islandRadius.TryGetValue(candidates[refused], out float refusedIsland);
            for (int i = refused + 1; i < candidates.Count; i++)
            {
                if (overlapped && known && islandRadius.TryGetValue(candidates[i], out float island) && island >= refusedIsland) continue;
                return i;
            }
            return -1;
        }
    }

    /// <summary>A roundabout mapped in OpenStreetMap and what the Roads Layer did with it.</summary>
    public sealed class RoundaboutSource
    {
        public RoundaboutSource(string sourceId, RoundaboutKind kind, RoadPoint centre, double radiusMetres, IEnumerable<string> roads, IEnumerable<string> names,
            RoundaboutHandling handling, string reason = "", string centreEndpointPrefix = "", int arms = 0,
            RoundaboutSize size = RoundaboutSize.Small, double widestRoadMetres = 0d)
        {
            SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
            Kind = kind;
            Centre = centre;
            RadiusMetres = radiusMetres;
            Roads = (roads ?? throw new ArgumentNullException(nameof(roads))).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToArray();
            Names = (names ?? Array.Empty<string>()).Where(n => n.Length != 0).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Handling = handling;
            Reason = reason ?? string.Empty;
            CentreEndpointPrefix = centreEndpointPrefix ?? string.Empty;
            Arms = arms;
            Size = size;
            WidestRoadMetres = widestRoadMetres;
        }

        /// <summary>For a collapsed ring, the game's roundabout size that fits it (<see cref="RoundaboutObjects.Fit"/>).</summary>
        public RoundaboutSize Size { get; }

        /// <summary>For a collapsed ring, the width of its widest approach road type in CS2 metres.</summary>
        public double WidestRoadMetres { get; }

        /// <summary>"osm:way:123" (the ring's lowest way id) or "osm:node:123" (a mini-roundabout).</summary>
        public string SourceId { get; }

        public RoundaboutKind Kind { get; }

        /// <summary>The ring's centre (area centroid) or the node, in CS2 metres.</summary>
        public RoadPoint Centre { get; }

        /// <summary>The ring's centre-line radius in CS2 metres (the radius of a circle of the ring's area); 0 for a mini-roundabout.</summary>
        public double RadiusMetres { get; }

        /// <summary>The ring's ways and the approach roads (a mini-roundabout: the roads through its node).</summary>
        public IReadOnlyList<string> Roads { get; }

        /// <summary>Street names of the ring and its approach roads, for the report.</summary>
        public IReadOnlyList<string> Names { get; }

        public RoundaboutHandling Handling { get; }

        /// <summary>Why the ring was kept or skipped; when collapsed, which check forced a smaller game roundabout than the mapped ring holds (empty when none did).</summary>
        public string Reason { get; }

        /// <summary>For a collapsed ring, the start of the centre node's endpoint identity ("osm:node:N:").</summary>
        public string CentreEndpointPrefix { get; }

        /// <summary>Approach roads joined at the centre of a collapsed ring.</summary>
        public int Arms { get; }
    }

    /// <summary>The game's roundabout the Mod places on one planned junction once the roads are built.</summary>
    public sealed class PlannedRoundabout : IPlannedNodeObject
    {
        public PlannedRoundabout(string endpoint, RoadPoint position, RoundaboutKind kind, RoundaboutSize size, double radiusMetres, double islandRadiusMetres, int arms, string feature, string source)
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            Position = position;
            Kind = kind;
            Size = size;
            RadiusMetres = radiusMetres;
            IslandRadiusMetres = islandRadiusMetres;
            Arms = arms;
            Feature = feature ?? throw new ArgumentNullException(nameof(feature));
            Source = source ?? throw new ArgumentNullException(nameof(source));
        }

        public string Endpoint { get; }
        public RoadPoint Position { get; }
        public RoundaboutKind Kind { get; }

        /// <summary>The game's roundabout size that fits the ring and its roads (<see cref="RoundaboutObjects.Fit"/>).</summary>
        public RoundaboutSize Size { get; }

        /// <summary>The ring's centre-line radius in CS2 metres.</summary>
        public double RadiusMetres { get; }

        /// <summary>The island radius in CS2 metres of the game's roundabout of <see cref="Size"/>.</summary>
        public double IslandRadiusMetres { get; }

        /// <summary>Planned roads meeting at the junction.</summary>
        public int Arms { get; }

        public string Feature { get; }

        /// <summary>The ring's lowest way id or the mini-roundabout node.</summary>
        public string Source { get; }

        /// <summary>
        /// The game's roundabouts to try: the planned size, then each smaller one (a smaller ring
        /// keeps clear of more of the roads round it). Never a larger one.
        /// </summary>
        public IReadOnlyList<string> PrefabCandidates()
        {
            var names = new List<string>();
            for (int s = (int)Size; s >= 0; s--) names.Add(RoundaboutObjects.PrefabName((RoundaboutSize)s));
            return names;
        }
    }

    /// <summary>The Roundabouts Layer: the game's roundabouts to place on planned junctions.</summary>
    public sealed class RoundaboutsPlan
    {
        public RoundaboutsPlan(IEnumerable<PlannedRoundabout> roundabouts, int keptAsRings)
        {
            Roundabouts = (roundabouts ?? throw new ArgumentNullException(nameof(roundabouts))).ToArray();
            KeptAsRings = keptAsRings;
        }

        /// <summary>Every planned roundabout object, in source order.</summary>
        public IReadOnlyList<PlannedRoundabout> Roundabouts { get; }

        /// <summary>Mapped rings built as one-way roads instead.</summary>
        public int KeptAsRings { get; }

        public int Count(RoundaboutKind kind) => Roundabouts.Count(r => r.Kind == kind);
    }

    /// <summary>
    /// The game's roundabout objects (SmallRoundabout01..XLRoundabout10, all of one island size per
    /// family) and the room each needs, measured in game: the island radius is 3, 7, 11 and 15 m and
    /// the game builds the ring road round it with its centre line at island + 2 m + half the widest
    /// road's width.
    /// </summary>
    public static class RoundaboutObjects
    {
        /// <summary>A ring larger than the game's XL ring by more than this stays a ring.</summary>
        public const double TooLargeMarginMetres = 5d;

        /// <summary>The road width (CS2 metres) assumed when no road type fits an approach road (a Small Road).</summary>
        public const double DefaultRoadWidthMetres = 16d;

        public static double IslandRadius(RoundaboutSize size) =>
            size == RoundaboutSize.Small ? 3d : size == RoundaboutSize.Medium ? 7d : size == RoundaboutSize.Large ? 11d : 15d;

        /// <summary>The centre-line radius of the ring road the game builds round the object, for roads of width <paramref name="roadWidth"/>.</summary>
        public static double RingRadius(RoundaboutSize size, double roadWidth) => IslandRadius(size) + 2d + roadWidth / 2d;

        /// <summary>The outer edge of that ring road.</summary>
        public static double OuterRadius(RoundaboutSize size, double roadWidth) => RingRadius(size, roadWidth) + roadWidth / 2d;

        /// <summary>The nearest the next junction on an approach road may be to the centre: the ring's outer edge, half the junction, 4 m of road.</summary>
        public static double ArmClearance(RoundaboutSize size, double roadWidth) => OuterRadius(size, roadWidth) + roadWidth / 2d + 4d;

        /// <summary>The shortest road piece the game builds beside a junction, in CS2 metres.</summary>
        public const double MinimumPieceMetres = 8d;

        /// <summary>The nearest the in and out carriageways of a divided approach may run beside each other where the straight part ends.</summary>
        public const double MinimumCarriagewayGapMetres = 3d;

        /// <summary>The most an approach road may turn where one of its ways ends inside the straight part (that node stays).</summary>
        public const double MaximumTurnAtWayEndDegrees = 15d;

        /// <summary>The most an approach road may turn where its straight part from the centre ends.</summary>
        public const double MaximumTurnDegrees = 45d;

        /// <summary>
        /// How far each approach road runs straight out from the centre: past the ring's outer edge
        /// by the game's shortest piece, so the game trims it to the ring and a piece is left.
        /// </summary>
        public static double StraightApproach(RoundaboutSize size, double roadWidth) => OuterRadius(size, roadWidth) + MinimumPieceMetres;

        /// <summary>The nearest any other road's edge may be to the centre.</summary>
        public static double RoadClearance(RoundaboutSize size, double roadWidth) => OuterRadius(size, roadWidth) + 2d;

        /// <summary>The first prefab of a size's family; the Mod places it, or the nearest valid one of that size.</summary>
        public static string PrefabName(RoundaboutSize size) => size + "Roundabout01";

        /// <summary>
        /// The largest game roundabout whose ring (centre line, for roads of <paramref name="roadWidth"/>)
        /// is no larger than the mapped ring's outer edge (<paramref name="radiusMetres"/> plus half
        /// <paramref name="ringWidth"/>; Small when none is), stepped down while <paramref name="blocked"/>
        /// gives a reason. On success <paramref name="reason"/> says which check forced a smaller one
        /// (empty when none did); null, with <paramref name="reason"/>, when the ring is too large for
        /// any or none fits.
        /// </summary>
        public static RoundaboutSize? Fit(double radiusMetres, double ringWidth, double roadWidth, Func<RoundaboutSize, string?> blocked, out string reason)
        {
            if (blocked == null) throw new ArgumentNullException(nameof(blocked));
            double largest = RingRadius(RoundaboutSize.XL, roadWidth);
            if (radiusMetres > largest + TooLargeMarginMetres)
            {
                reason = "its ring (" + RoundaboutCollapse.Metres(radiusMetres) + " radius in the game) is larger than the game's largest roundabout ("
                    + RoundaboutCollapse.Metres(largest) + " for its roads)";
                return null;
            }
            double outer = radiusMetres + ringWidth / 2d;
            RoundaboutSize holds = RoundaboutSize.Small;
            for (RoundaboutSize s = RoundaboutSize.Medium; s <= RoundaboutSize.XL; s++)
                if (RingRadius(s, roadWidth) <= outer) holds = s;
            string why = string.Empty;
            for (RoundaboutSize s = holds; s >= RoundaboutSize.Small; s--)
            {
                string? blockedWhy = blocked(s);
                if (blockedWhy == null)
                {
                    reason = s == holds ? string.Empty : StepDown(holds, outer, blockedWhy: why);
                    return s;
                }
                why = blockedWhy;
            }
            reason = "no game roundabout fits: " + why;
            return null;
        }

        /// <summary>The report's reason for a game roundabout smaller than the mapped ring holds: the check that refused the next size up.</summary>
        internal static string StepDown(RoundaboutSize holds, double outer, string blockedWhy) =>
            "smaller than the mapped ring holds (" + holds + ", its outer edge " + RoundaboutCollapse.Metres(outer) + " from the centre): " + blockedWhy;
    }

    /// <summary>
    /// The Roads Layer step that turns small OpenStreetMap roundabout rings into one junction:
    /// the ring's ways are dropped, a node is added at the ring's centre, and the approach roads
    /// are led to it. Runs on the source ways, before the network is split at junctions.
    /// </summary>
    internal static class RoundaboutCollapse
    {

        /// <summary>The most road pieces (a divided approach counts its two carriageways) joined to one roundabout.</summary>
        public const int MaximumArms = 8;

        // Synthetic centre node ids: far above any OpenStreetMap node id.
        private const long CentreIdBase = 1L << 60;

        internal sealed class Result
        {
            public Result(TransportDataset dataset, IReadOnlyList<TransportWay> selected, IReadOnlyList<RoundaboutSource> sources, IReadOnlyList<ReportEntry> roadEntries)
            {
                Dataset = dataset; Selected = selected; Sources = sources; RoadEntries = roadEntries;
            }
            public TransportDataset Dataset { get; }
            public IReadOnlyList<TransportWay> Selected { get; }
            public IReadOnlyList<RoundaboutSource> Sources { get; }
            /// <summary>Roads report entries for the ring ways dropped and the carriageways joined.</summary>
            public IReadOnlyList<ReportEntry> RoadEntries { get; }
        }

        public static bool IsRingWay(TransportWay way)
        {
            string j = way.Semantics.Junction;
            return string.Equals(j, "roundabout", StringComparison.OrdinalIgnoreCase) || string.Equals(j, "circular", StringComparison.OrdinalIgnoreCase);
        }

        /// <param name="width">The road type width a way would be built with, or null when none fits.</param>
        /// <param name="raised">Whether a way is a bridge, a tunnel or otherwise off the ground.</param>
        /// <param name="sourceId">The way's source id.</param>
        /// <param name="feature">The way's Roads report entry name.</param>
        /// <param name="keep">Rings (by source id) to keep as rings, with why.</param>
        public static Result Run(TransportDataset dataset, IReadOnlyList<TransportWay> selected, MapCoordinateContext context, double mapSizeMetres,
            Func<TransportWay, double?> width, Func<TransportWay, bool> raised, Func<TransportWay, string> sourceId, Func<TransportWay, string> feature,
            IReadOnlyDictionary<string, string>? keep = null)
        {
            var nodes = dataset.Nodes.ToDictionary(n => n.OsmNodeId);
            var centres = new Dictionary<long, RoadPoint>();
            RoadPoint At(long node)
            {
                if (centres.TryGetValue(node, out RoadPoint c)) return c;
                Cs2HorizontalCoordinate p = context.RealToCS2(nodes[node].Coordinate);
                return new RoadPoint(p.X, p.Z);
            }
            double half = mapSizeMetres / 2d;
            var sources = new List<RoundaboutSource>();
            var roadEntries = new List<ReportEntry>();
            var removed = new HashSet<long>();
            var replaced = new Dictionary<long, TransportWay>();
            var newNodes = new List<TransportNode>();

            var selectedIds = new HashSet<long>(selected.Select(w => w.OsmWayId));
            List<TransportWay> ringWays = selected.Where(IsRingWay).ToList();
            var otherRingNodes = new HashSet<long>(dataset.Ways.Where(w => IsRingWay(w) && !selectedIds.Contains(w.OsmWayId)).SelectMany(w => w.OrderedNodeIds));
            // The selected network as mapped: each node's neighbours (with the way) and ways, each way's box.
            var neighbours = new Dictionary<long, List<(long Way, long Node)>>();
            var waysAt = new Dictionary<long, List<TransportWay>>();
            var boxes = new Dictionary<long, (double MinX, double MaxX, double MinZ, double MaxZ)>();
            var wayOrder = new Dictionary<long, int>();
            var nearbyWays = new RaisedShape.Grid();
            if (ringWays.Count != 0)
                foreach (TransportWay way in selected)
                {
                    IReadOnlyList<long> ids = way.OrderedNodeIds;
                    var points = ids.Select(At).ToList();
                    var box = (MinX: points.Min(p => p.X), MaxX: points.Max(p => p.X), MinZ: points.Min(p => p.Z), MaxZ: points.Max(p => p.Z));
                    boxes[way.OsmWayId] = box;
                    int index = wayOrder.Count;
                    wayOrder.Add(way.OsmWayId, index);
                    nearbyWays.Add(index, (box.MinX, box.MinZ, box.MaxX, box.MaxZ));
                    for (int i = 0; i < ids.Count; i++)
                    {
                        if (!neighbours.TryGetValue(ids[i], out var list)) neighbours.Add(ids[i], list = new List<(long Way, long Node)>());
                        if (i > 0 && ids[i - 1] != ids[i]) list.Add((way.OsmWayId, ids[i - 1]));
                        if (i < ids.Count - 1 && ids[i + 1] != ids[i]) list.Add((way.OsmWayId, ids[i + 1]));
                        if (!waysAt.TryGetValue(ids[i], out var at)) waysAt.Add(ids[i], at = new List<TransportWay>());
                        if (!at.Contains(way)) at.Add(way);
                    }
                }

            foreach (List<TransportWay> component in Components(ringWays))
            {
                TransportWay first = component.OrderBy(w => w.OsmWayId).First();
                string id = sourceId(first);
                var ringNodes = new HashSet<long>(component.SelectMany(w => w.OrderedNodeIds));
                List<long>? cycle = Cycle(component);
                RoadPoint centre;
                double radius;
                if (cycle != null)
                {
                    (centre, radius) = Disc(cycle.Select(At).ToList());
                }
                else
                {
                    var points = ringNodes.Select(At).ToList();
                    centre = new RoadPoint(points.Average(p => p.X), points.Average(p => p.Z));
                    radius = points.Average(p => Distance(p, centre));
                }

                // Every selected non-ring road touching the ring, with where.
                var arms = new List<(TransportWay Way, int Index)>();
                bool through = false;
                foreach (TransportWay way in ringNodes.SelectMany(n => waysAt[n]).Distinct().OrderBy(w => wayOrder[w.OsmWayId]))
                {
                    if (IsRingWay(way)) continue;
                    int[] at = Enumerable.Range(0, way.OrderedNodeIds.Count).Where(i => ringNodes.Contains(way.OrderedNodeIds[i])).ToArray();
                    if (at.Length == 0) continue;
                    if (at.Length > 1) through = true;
                    foreach (int i in at) arms.Add((way, i));
                }
                var names = component.Select(w => w.Semantics.Name).Concat(arms.Select(a => a.Way.Semantics.Name));
                var roads = component.Select(sourceId).Concat(arms.Select(a => sourceId(a.Way)));

                void Keep(string reason) => sources.Add(new RoundaboutSource(id, RoundaboutKind.Ring, centre, radius, roads, names, RoundaboutHandling.KeptAsRing, reason));
                if (Math.Abs(centre.X) > half || Math.Abs(centre.Z) > half)
                {
                    sources.Add(new RoundaboutSource(id, RoundaboutKind.Ring, centre, radius, roads, names, RoundaboutHandling.Skipped, "outside the map"));
                    continue;
                }
                if (keep != null && keep.TryGetValue(id, out string? keepReason)) { Keep(keepReason); continue; }
                if (cycle == null)
                {
                    Keep(ringNodes.Any(otherRingNodes.Contains) ? "part of its ring is a road the Detail level leaves out" : "its ring is not one closed loop in the data");
                    continue;
                }
                if (Math.Abs(centre.X) + radius > half || Math.Abs(centre.Z) + radius > half) { Keep("it lies on the edge of the map"); continue; }
                if (through) { Keep("a road runs across the ring"); continue; }
                if (component.Any(raised) || arms.Any(a => raised(a.Way))) { Keep("a bridge or tunnel meets it"); continue; }
                double roadWidth = arms.Select(a => width(a.Way)).Where(w => w.HasValue).Select(w => w!.Value).DefaultIfEmpty(RoundaboutObjects.DefaultRoadWidthMetres).Max();

                // Lead every approach road to the centre; join the two carriageways of a divided approach.
                long centreId = CentreIdBase + cycle.Min();
                centres[centreId] = centre;
                var rerouted = new Dictionary<long, TransportWay>();
                var armEnds = new List<(TransportWay Way, long Outer, bool Inbound)>();
                foreach (var group in arms.GroupBy(a => a.Way.OsmWayId))
                {
                    // A road between two roundabouts was already led to the other one's centre.
                    TransportWay way = replaced.TryGetValue(group.Key, out TransportWay? earlier) ? earlier : group.First().Way;
                    List<long> ids = way.OrderedNodeIds.ToList();
                    int index = ids.FindIndex(ringNodes.Contains);
                    bool atEnd = index == ids.Count - 1;
                    ids[index] = centreId;
                    // Drop vertices inside the ring next to the joined end.
                    if (atEnd) while (ids.Count > 2 && Distance(At(ids[ids.Count - 2]), centre) < radius) ids.RemoveAt(ids.Count - 2);
                    else if (index == 0) while (ids.Count > 2 && Distance(At(ids[1]), centre) < radius) ids.RemoveAt(1);
                    var rewritten = new TransportWay(way.OsmWayId, ids, way.Tags);
                    rerouted[way.OsmWayId] = rewritten;
                    if (index == 0 || atEnd)
                    {
                        TransportOnewayDirection direction = way.Semantics.Oneway;
                        bool oneWay = direction == TransportOnewayDirection.Forward || direction == TransportOnewayDirection.Reverse;
                        if (oneWay) armEnds.Add((rewritten, atEnd ? ids[0] : ids[ids.Count - 1], atEnd == (direction == TransportOnewayDirection.Forward)));
                    }
                }
                var joined = new List<(TransportWay Kept, TransportWay Dropped)>();
                foreach (var pair in armEnds.GroupBy(a => a.Outer).Where(g => g.Count() == 2 && g.Count(a => a.Inbound) == 1))
                {
                    var two = pair.OrderBy(a => a.Way.OsmWayId).ToArray();
                    joined.Add((two[0].Way, two[1].Way));
                }
                foreach ((TransportWay kept, TransportWay dropped) in joined)
                {
                    rerouted[kept.OsmWayId] = TwoWay(kept, dropped);
                    rerouted.Remove(dropped.OsmWayId);
                }

                int armCount = arms.Count - joined.Count;
                if (armCount < 2) { Keep(armCount == 0 ? "no road meets it" : "only one road meets it"); continue; }
                if (armCount > MaximumArms) { Keep(armCount + " roads meet it, more than World Engine joins to one roundabout (" + MaximumArms + ")"); continue; }
                // The game's roundabout that keeps clear of the next junctions and the roads round it.
                var ignored = new HashSet<long>(component.Select(w => w.OsmWayId).Concat(joined.Select(j => j.Dropped.OsmWayId)));
                var walked = new HashSet<long>(arms.Select(a => a.Way.OsmWayId));
                (double armGap, string armName) = (double.MaxValue, string.Empty);
                foreach (TransportWay way in rerouted.Values)
                {
                    double gap = NextJunction(way, centreId, centre, ignored, walked, neighbours, waysAt, replaced, At);
                    if (gap < armGap) (armGap, armName) = (gap, way.Semantics.Name);
                }
                (double roadGap, string roadName) = (double.MaxValue, string.Empty);
                double reach = RoundaboutObjects.RoadClearance(RoundaboutSize.XL, roadWidth) + 20d;
                foreach (int index in nearbyWays.Nearby((centre.X - reach, centre.Z - reach, centre.X + reach, centre.Z + reach)))
                {
                    TransportWay original = selected[index];
                    if (walked.Contains(original.OsmWayId) || ignored.Contains(original.OsmWayId) || removed.Contains(original.OsmWayId)) continue;
                    var box = boxes[original.OsmWayId];
                    double dx = Math.Max(Math.Max(box.MinX - centre.X, centre.X - box.MaxX), 0d), dz = Math.Max(Math.Max(box.MinZ - centre.Z, centre.Z - box.MaxZ), 0d);
                    if (Math.Sqrt(dx * dx + dz * dz) > reach) continue;
                    TransportWay way = replaced.TryGetValue(original.OsmWayId, out TransportWay? r) ? r : original;
                    double gap = double.MaxValue;
                    for (int i = 1; i < way.OrderedNodeIds.Count; i++) gap = Math.Min(gap, SegmentDistance(centre, At(way.OrderedNodeIds[i - 1]), At(way.OrderedNodeIds[i])));
                    gap -= (width(way) ?? RoundaboutObjects.DefaultRoadWidthMetres) / 2d;
                    if (gap < roadGap) (roadGap, roadName) = (gap, way.Semantics.Name);
                }
                string Named(string name) => name.Length == 0 ? string.Empty : " (" + name + ")";
                // The next vertex past `node` on the one other way through it.
                RoadPoint? Onward(long node, long fromWay)
                {
                    if (!waysAt.TryGetValue(node, out List<TransportWay>? list)) return null;
                    TransportWay? next = list.FirstOrDefault(w => w.OsmWayId != fromWay && !ignored.Contains(w.OsmWayId));
                    if (next == null) return null;
                    if (replaced.TryGetValue(next.OsmWayId, out TransportWay? r)) next = r;
                    IReadOnlyList<long> ids = next.OrderedNodeIds;
                    int k = ids.ToList().IndexOf(node);
                    return k == 0 && ids.Count > 1 ? At(ids[1]) : k == ids.Count - 1 && k > 0 ? At(ids[k - 1]) : (RoadPoint?)null;
                }
                int Degree(long node) => neighbours.TryGetValue(node, out var list) ? list.Where(n => !ignored.Contains(n.Way)).Select(n => n.Node).Distinct().Count() : 0;
                double ringWidth = component.Select(width).Where(w => w.HasValue).Select(w => w!.Value).DefaultIfEmpty(roadWidth).Max();
                RoundaboutSize? fit = RoundaboutObjects.Fit(radius, ringWidth, roadWidth, s =>
                {
                    double needArm = RoundaboutObjects.ArmClearance(s, roadWidth), needRoad = RoundaboutObjects.RoadClearance(s, roadWidth);
                    if (armGap < needArm)
                        return "the next junction on an approach road" + Named(armName) + " is " + Metres(armGap) + " from its centre; the game's "
                            + s + " roundabout needs " + Metres(needArm);
                    if (roadGap < needRoad)
                        return "another road" + Named(roadName) + " comes within " + Metres(Math.Max(roadGap, 0d)) + " of its centre; the game's " + s + " roundabout needs " + Metres(needRoad);
                    return Crowded(rerouted.Values, centreId, centre, RoundaboutObjects.RingRadius(s, roadWidth), width, At)
                        ?? Straighten(rerouted.Values, centreId, centre, RoundaboutObjects.StraightApproach(s, roadWidth), s, Degree, width, At, Onward).Reason;
                }, out string unfit);
                if (fit == null) { Keep(unfit); continue; }
                string smaller = unfit;
                // Every approach road leaves the centre straight out past the game's ring (its vertices nearer are dropped).
                foreach (TransportWay way in Straighten(rerouted.Values, centreId, centre, RoundaboutObjects.StraightApproach(fit.Value, roadWidth), fit.Value, Degree, width, At, Onward).Ways)
                    rerouted[way.OsmWayId] = way;

                foreach (TransportWay way in component)
                {
                    removed.Add(way.OsmWayId);
                    roadEntries.Add(new ReportEntry(Outcome.Approximated, feature(way), "part of the roundabout " + id + ", built as one junction carrying the game's roundabout (see Roundabouts)"));
                }
                foreach ((TransportWay kept, TransportWay dropped) in joined)
                {
                    removed.Add(dropped.OsmWayId);
                    roadEntries.Add(new ReportEntry(Outcome.Approximated, feature(dropped), "one carriageway of a divided approach to the roundabout " + id
                        + ", joined with " + sourceId(kept) + " as one two-way road"));
                }
                foreach (KeyValuePair<long, TransportWay> pair in rerouted) replaced[pair.Key] = pair.Value;
                newNodes.Add(new TransportNode(centreId, context.CS2ToReal(new Cs2HorizontalCoordinate(centre.X, centre.Z))));
                sources.Add(new RoundaboutSource(id, RoundaboutKind.Ring, centre, radius, roads, names, RoundaboutHandling.Collapsed, smaller,
                    "osm:node:" + centreId.ToString(CultureInfo.InvariantCulture) + ":", armCount, fit.Value, roadWidth));
            }

            // Mini-roundabouts stay on their nodes.
            var roadsByNode = new Dictionary<long, List<TransportWay>>();
            foreach (TransportWay way in selected)
                foreach (long node in way.OrderedNodeIds.Distinct())
                {
                    if (!roadsByNode.TryGetValue(node, out List<TransportWay>? list)) roadsByNode.Add(node, list = new List<TransportWay>());
                    list.Add(way);
                }
            foreach (TransportNode node in dataset.Nodes)
            {
                if (!node.Tags.Any(t => t.Key == "highway" && t.Value == "mini_roundabout")) continue;
                RoadPoint p = At(node.OsmNodeId);
                roadsByNode.TryGetValue(node.OsmNodeId, out List<TransportWay>? through);
                through ??= new List<TransportWay>();
                string id = "osm:node:" + node.OsmNodeId.ToString(CultureInfo.InvariantCulture);
                RoundaboutHandling handling = Math.Abs(p.X) > half || Math.Abs(p.Z) > half || through.Count == 0 ? RoundaboutHandling.Skipped : RoundaboutHandling.OnNode;
                string reason = Math.Abs(p.X) > half || Math.Abs(p.Z) > half ? "outside the map" : through.Count == 0 ? "on roads the Detail level leaves out" : string.Empty;
                sources.Add(new RoundaboutSource(id, RoundaboutKind.Mini, p, 0d, through.Select(sourceId), through.Select(w => w.Semantics.Name), handling, reason));
            }

            // Rings the Detail level leaves out altogether.
            foreach (List<TransportWay> component in Components(dataset.Ways.Where(w => IsRingWay(w) && !selectedIds.Contains(w.OsmWayId)
                && w.OrderedNodeIds.All(nodes.ContainsKey)).ToList()))
            {
                if (component.SelectMany(w => w.OrderedNodeIds).Any(n => ringWays.Any(r => r.OrderedNodeIds.Contains(n)))) continue;
                var points = component.SelectMany(w => w.OrderedNodeIds).Distinct().Select(At).ToList();
                var centre = new RoadPoint(points.Average(q => q.X), points.Average(q => q.Z));
                bool outside = Math.Abs(centre.X) > half || Math.Abs(centre.Z) > half;
                TransportWay first = component.OrderBy(w => w.OsmWayId).First();
                sources.Add(new RoundaboutSource(sourceId(first), RoundaboutKind.Ring, centre, points.Average(q => Distance(q, centre)), component.Select(sourceId),
                    component.Select(w => w.Semantics.Name), RoundaboutHandling.Skipped, outside ? "outside the map" : "on roads the Detail level leaves out"));
            }

            if (removed.Count == 0 && replaced.Count == 0)
                return new Result(dataset, selected, Ordered(sources), roadEntries);
            TransportWay[] ways = selected.Where(w => !removed.Contains(w.OsmWayId)).Select(w => replaced.TryGetValue(w.OsmWayId, out TransportWay? r) ? r : w).ToArray();
            var rewrittenDataset = new TransportDataset(dataset.Nodes.Concat(newNodes),
                dataset.Ways.Where(w => !removed.Contains(w.OsmWayId)).Select(w => replaced.TryGetValue(w.OsmWayId, out TransportWay? r) ? r : w),
                dataset.Relations,
                dataset.Dispositions.Where(d => d.ElementType != TransportSourceElementType.Way || !removed.Contains(d.SourceId))
                    .Concat(newNodes.Select(n => new TransportSourceDisposition(TransportSourceElementType.Node, n.OsmNodeId, TransportSourceDispositionKind.Represented, "roundabout-centre"))));
            return new Result(rewrittenDataset, ways, Ordered(sources), roadEntries);
        }

        // How far from the centre the first junction or road end lies along an approach road (both
        // ways when the road runs through the centre), following the roads it continues into.
        private static double NextJunction(TransportWay arm, long centreId, RoadPoint centre, HashSet<long> ignored, HashSet<long> walked,
            Dictionary<long, List<(long Way, long Node)>> neighbours, Dictionary<long, List<TransportWay>> waysAt, Dictionary<long, TransportWay> replaced, Func<long, RoadPoint> at)
        {
            int Degree(long node) => neighbours.TryGetValue(node, out var list) ? list.Where(n => !ignored.Contains(n.Way)).Select(n => n.Node).Distinct().Count() : 0;
            double Walk(TransportWay way, int index, int dir)
            {
                for (int step = 0; step < 64; step++)
                {
                    IReadOnlyList<long> ids = way.OrderedNodeIds;
                    int j = index + dir;
                    for (; j >= 0 && j < ids.Count; j += dir)
                        if (Degree(ids[j]) != 2) return Distance(at(ids[j]), centre);
                    long end = ids[j - dir];
                    TransportWay? next = waysAt.TryGetValue(end, out List<TransportWay>? list)
                        ? list.FirstOrDefault(w => w.OsmWayId != way.OsmWayId && !ignored.Contains(w.OsmWayId)) : null;
                    if (next == null) return Distance(at(end), centre);
                    if (replaced.TryGetValue(next.OsmWayId, out TransportWay? r)) next = r;
                    int k = next.OrderedNodeIds.ToList().IndexOf(end);
                    if (k != 0 && k != next.OrderedNodeIds.Count - 1) return Distance(at(end), centre);
                    walked.Add(next.OsmWayId);
                    (way, index, dir) = (next, k, k == 0 ? 1 : -1);
                }
                return double.MaxValue;
            }
            double best = double.MaxValue;
            for (int i = 0; i < arm.OrderedNodeIds.Count; i++)
            {
                if (arm.OrderedNodeIds[i] != centreId) continue;
                if (i > 0) best = Math.Min(best, Walk(arm, i, -1));
                if (i < arm.OrderedNodeIds.Count - 1) best = Math.Min(best, Walk(arm, i, 1));
            }
            return best;
        }

        // The approach roads led straight from the centre out to `reach`: the vertices nearer are
        // dropped. A reason instead when one cannot be (it ends, or meets another road, nearer), when
        // one turns more than MaximumTurnDegrees where the straight part ends, or when two
        // neighbouring roads are closer there than their half widths (an in and an out carriageway: MinimumCarriagewayGapMetres).
        private static (List<TransportWay> Ways, string? Reason) Straighten(IEnumerable<TransportWay> arms, long centreId, RoadPoint centre, double reach, RoundaboutSize size,
            Func<long, int> degree, Func<TransportWay, double?> width, Func<long, RoadPoint> at, Func<long, long, RoadPoint?> onward)
        {
            var ways = new List<TransportWay>();
            var directions = new List<(double Angle, double Width, int Flow)>();
            string Named(TransportWay w) => w.Semantics.Name.Length == 0 ? string.Empty : " (" + w.Semantics.Name + ")";
            string needs = "; the game's " + size + " roundabout needs it straight for " + Metres(reach);
            foreach (TransportWay way in arms)
            {
                IReadOnlyList<long> ids = way.OrderedNodeIds;
                var drop = new HashSet<int>();
                int forward = way.Semantics.Oneway == TransportOnewayDirection.Forward ? 1 : way.Semantics.Oneway == TransportOnewayDirection.Reverse ? -1 : 0;
                for (int i = 0; i < ids.Count; i++)
                {
                    if (ids[i] != centreId) continue;
                    foreach (int dir in new[] { -1, 1 })
                    {
                        int j = i + dir;
                        if (j < 0 || j >= ids.Count) continue;
                        RoadPoint? beyond = null;
                        for (; Distance(at(ids[j]), centre) < reach; j += dir)
                        {
                            bool end = j == 0 || j == ids.Count - 1;
                            // A road carrying on nearly straight into another way may keep that node.
                            beyond = end && degree(ids[j]) == 2 ? onward(ids[j], way.OsmWayId) : null;
                            if (beyond.HasValue && Turn(centre, at(ids[j]), beyond.Value) <= RoundaboutObjects.MaximumTurnAtWayEndDegrees) break;
                            if (end || degree(ids[j]) != 2)
                                return (ways, "an approach road" + Named(way) + " ends or meets another road " + Metres(Distance(at(ids[j]), centre)) + " from its centre" + needs);
                            drop.Add(j);
                            beyond = null;
                        }
                        RoadPoint first = at(ids[j]);
                        double angle = Math.Atan2(first.Z - centre.Z, first.X - centre.X);
                        if (beyond.HasValue || (j + dir >= 0 && j + dir < ids.Count))
                        {
                            RoadPoint next = beyond ?? at(ids[j + dir]);
                            double turn = Math.Abs(Math.IEEERemainder(Math.Atan2(next.Z - first.Z, next.X - first.X) - angle, 2 * Math.PI)) * 180d / Math.PI;
                            if (turn > RoundaboutObjects.MaximumTurnDegrees)
                                return (ways, "an approach road" + Named(way) + " turns " + turn.ToString("0", CultureInfo.InvariantCulture) + " degrees " + Metres(Distance(first, centre))
                                    + " from its centre" + needs + " and turning at most " + RoundaboutObjects.MaximumTurnDegrees.ToString("0", CultureInfo.InvariantCulture) + " degrees there");
                        }
                        directions.Add((angle, width(way) ?? RoundaboutObjects.DefaultRoadWidthMetres, dir < 0 ? forward : -forward));
                    }
                }
                ways.Add(drop.Count == 0 ? way : new TransportWay(way.OsmWayId, ids.Where((_, k) => !drop.Contains(k)).ToList(), way.Tags));
            }
            directions.Sort((a, b) => a.Angle.CompareTo(b.Angle));
            for (int i = 0; i < directions.Count && directions.Count > 1; i++)
            {
                var a = directions[i];
                var b = directions[(i + 1) % directions.Count];
                double gap = b.Angle - a.Angle;
                if (gap <= 0) gap += 2 * Math.PI;
                // The two carriageways of a divided approach, one in and one out, may run side by side, but not on top of each other.
                double need = a.Flow * b.Flow == -1 ? RoundaboutObjects.MinimumCarriagewayGapMetres : (a.Width + b.Width) / 2d;
                if (reach * gap < need)
                    return (ways, "two of its roads run too close together " + Metres(reach) + " from its centre (" + Metres(reach * gap) + " apart, "
                        + Metres(need) + " needed)");
            }
            return (ways, null);
        }

        // How far a road from the centre through `through` turns there to reach `next`, in degrees.
        private static double Turn(RoadPoint centre, RoadPoint through, RoadPoint next) =>
            Math.Abs(Math.IEEERemainder(Math.Atan2(next.Z - through.Z, next.X - through.X) - Math.Atan2(through.Z - centre.Z, through.X - centre.X), 2 * Math.PI)) * 180d / Math.PI;

        private static double SegmentDistance(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, length = dx * dx + dz * dz;
            double t = length < 1e-9 ? 0d : Math.Max(0d, Math.Min(1d, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / length));
            return Distance(p, new RoadPoint(a.X + t * dx, a.Z + t * dz));
        }

        private static IReadOnlyList<RoundaboutSource> Ordered(List<RoundaboutSource> sources) => sources.OrderBy(s => s.SourceId, StringComparer.Ordinal).ToArray();

        // One carriageway of a divided approach made two-way: the lane counts of both.
        private static TransportWay TwoWay(TransportWay kept, TransportWay dropped)
        {
            string? Lanes(TransportWay w) => w.Tags.FirstOrDefault(t => t.Key == "lanes")?.Value;
            int.TryParse(Lanes(kept), NumberStyles.Integer, CultureInfo.InvariantCulture, out int a);
            int.TryParse(Lanes(dropped), NumberStyles.Integer, CultureInfo.InvariantCulture, out int b);
            var tags = kept.Tags.Where(t => t.Key != "oneway" && !t.Key.StartsWith("lanes", StringComparison.Ordinal)
                && !t.Key.StartsWith("turn:lanes", StringComparison.Ordinal)).ToList();
            tags.Add(new TransportTag("oneway", "no"));
            if (a > 0 && b > 0) tags.Add(new TransportTag("lanes", (a + b).ToString(CultureInfo.InvariantCulture)));
            return new TransportWay(kept.OsmWayId, kept.OrderedNodeIds, tags);
        }

        // Two neighbouring approach roads whose half widths do not fit side by side where they leave
        // the roundabout (the ring's outer edge). The two one-way carriageways of a divided approach,
        // one in and one out, may meet the ring side by side.
        private static string? Crowded(IEnumerable<TransportWay> arms, long centreId, RoadPoint centre, double radius, Func<TransportWay, double?> width, Func<long, RoadPoint> at)
        {
            var directions = new List<(double Angle, double Width, int Flow)>();
            foreach (TransportWay way in arms)
            {
                IReadOnlyList<long> ids = way.OrderedNodeIds;
                double w = width(way) ?? 0d;
                int forward = way.Semantics.Oneway == TransportOnewayDirection.Forward ? 1 : way.Semantics.Oneway == TransportOnewayDirection.Reverse ? -1 : 0;
                for (int i = 0; i < ids.Count; i++)
                {
                    if (ids[i] != centreId) continue;
                    foreach (int j in new[] { i - 1, i + 1 })
                    {
                        if (j < 0 || j >= ids.Count) continue;
                        RoadPoint p = at(ids[j]);
                        // +1 travels in to the roundabout, -1 out of it, 0 both ways.
                        directions.Add((Math.Atan2(p.Z - centre.Z, p.X - centre.X), w, j < i ? forward : -forward));
                    }
                }
            }
            if (directions.Count < 2) return null;
            double outer = radius + directions.Max(d => d.Width) / 2d;
            directions.Sort((a, b) => a.Angle.CompareTo(b.Angle));
            for (int i = 0; i < directions.Count; i++)
            {
                var a = directions[i];
                var b = directions[(i + 1) % directions.Count];
                if (a.Flow * b.Flow == -1) continue;
                double gap = b.Angle - a.Angle;
                if (gap <= 0) gap += 2 * Math.PI;
                if (outer * gap < (a.Width + b.Width) / 2d)
                    return "two of its roads leave it too close together for their width (" + Metres(outer * gap) + " apart at the edge of the roundabout, "
                        + Metres((a.Width + b.Width) / 2d) + " needed)";
            }
            return null;
        }
        // Ring ways sharing a node, grouped.
        private static IEnumerable<List<TransportWay>> Components(List<TransportWay> ways)
        {
            var parent = Enumerable.Range(0, ways.Count).ToArray();
            int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            var byNode = new Dictionary<long, int>();
            for (int i = 0; i < ways.Count; i++)
                foreach (long n in ways[i].OrderedNodeIds)
                {
                    if (byNode.TryGetValue(n, out int other)) parent[Find(i)] = Find(other);
                    else byNode.Add(n, i);
                }
            return Enumerable.Range(0, ways.Count).GroupBy(Find).Select(g => g.Select(i => ways[i]).ToList()).OrderBy(c => c.Min(w => w.OsmWayId));
        }

        // The ring's nodes in order round the loop, or null when the ways are not one simple closed loop.
        private static List<long>? Cycle(List<TransportWay> ways)
        {
            var neighbours = new Dictionary<long, HashSet<long>>();
            int edges = 0;
            foreach (TransportWay way in ways)
                for (int i = 1; i < way.OrderedNodeIds.Count; i++)
                {
                    long a = way.OrderedNodeIds[i - 1], b = way.OrderedNodeIds[i];
                    if (a == b) continue;
                    if (!neighbours.TryGetValue(a, out HashSet<long>? na)) neighbours.Add(a, na = new HashSet<long>());
                    if (!neighbours.TryGetValue(b, out HashSet<long>? nb)) neighbours.Add(b, nb = new HashSet<long>());
                    if (na.Add(b)) edges++;
                    nb.Add(a);
                }
            if (neighbours.Count < 3 || edges != neighbours.Count || neighbours.Values.Any(n => n.Count != 2)) return null;
            long start = neighbours.Keys.Min();
            var cycle = new List<long> { start };
            long previous = start, current = neighbours[start].Min();
            while (current != start)
            {
                cycle.Add(current);
                long next = neighbours[current].First(n => n != previous);
                previous = current; current = next;
                if (cycle.Count > neighbours.Count) return null;
            }
            return cycle.Count == neighbours.Count ? cycle : null;
        }

        // The polygon's area centroid and the radius of a circle of equal area.
        private static (RoadPoint Centre, double Radius) Disc(List<RoadPoint> ring)
        {
            double area = 0, cx = 0, cz = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                RoadPoint p = ring[i], q = ring[(i + 1) % ring.Count];
                double cross = p.X * q.Z - q.X * p.Z;
                area += cross; cx += (p.X + q.X) * cross; cz += (p.Z + q.Z) * cross;
            }
            area /= 2;
            if (Math.Abs(area) < 1e-6)
            {
                var c = new RoadPoint(ring.Average(p => p.X), ring.Average(p => p.Z));
                return (c, ring.Average(p => Distance(p, c)));
            }
            return (new RoadPoint(cx / (6 * area), cz / (6 * area)), Math.Sqrt(Math.Abs(area) / Math.PI));
        }

        internal static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        internal static string Metres(double m) => m.ToString("0.#", CultureInfo.InvariantCulture) + " m";
    }
}
