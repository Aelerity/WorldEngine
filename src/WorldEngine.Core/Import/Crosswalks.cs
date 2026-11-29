using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>What OpenStreetMap says about a pedestrian crossing of a road.</summary>
    public enum CrossingMarking
    {
        /// <summary>A crossing with markings (zebra, lines, signals, or a crossing with no marking tag).</summary>
        Marked,

        /// <summary>crossing=unmarked (or informal), or crossing:markings=no: people cross, nothing is painted.</summary>
        Unmarked,

        /// <summary>crossing=no: there is no crossing here.</summary>
        NoCrossing
    }

    /// <summary>
    /// One pedestrian crossing mapped on a node of the road network (highway=crossing, crossing=*,
    /// or the node a footway=crossing way shares with a road), kept aside by the Roads Layer before
    /// its clean-up drops node tags.
    /// </summary>
    public sealed class CrossingSource
    {
        public CrossingSource(string sourceId, CrossingMarking marking, RoadPoint position, IEnumerable<string> roads, string detail = "")
        {
            SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
            Marking = marking;
            Position = position;
            Roads = (roads ?? throw new ArgumentNullException(nameof(roads))).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToArray();
            Detail = detail ?? string.Empty;
        }

        /// <summary>"osm:node:123".</summary>
        public string SourceId { get; }

        public CrossingMarking Marking { get; }

        /// <summary>Where it is mapped, in CS2 metres from the map centre.</summary>
        public RoadPoint Position { get; }

        /// <summary>The source ids of the planned-for roads (kept by the Detail level) through the node; empty when none.</summary>
        public IReadOnlyList<string> Roads { get; }

        /// <summary>Where the crossing was read from, for the report (a footway=crossing way, say).</summary>
        public string Detail { get; }

        /// <summary>
        /// What a node's (or a crossing way's) tags say about a crossing, or null for none.
        /// crossing:markings wins over crossing; a crossing without either is taken as marked.
        /// </summary>
        public static CrossingMarking? Classify(IReadOnlyDictionary<string, string> tags)
        {
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            if (tags.ContainsKey("railway")) return null;
            tags.TryGetValue("crossing", out string? crossing);
            if (crossing == "no") return CrossingMarking.NoCrossing;
            tags.TryGetValue("highway", out string? highway);
            bool isCrossing = highway == "crossing" || crossing != null
                || (tags.TryGetValue("traffic_signals", out string? signals) && signals == "crossing")
                || IsCrossingWay(tags);
            if (!isCrossing) return null;
            if (tags.TryGetValue("crossing:markings", out string? markings)) return markings == "no" ? CrossingMarking.Unmarked : CrossingMarking.Marked;
            if (crossing == "unmarked" || crossing == "informal") return CrossingMarking.Unmarked;
            return CrossingMarking.Marked;
        }

        private static bool IsCrossingWay(IReadOnlyDictionary<string, string> tags) =>
            (tags.TryGetValue("footway", out string? f) && f == "crossing") || (tags.TryGetValue("cycleway", out string? c) && c == "crossing")
            || (tags.TryGetValue("path", out string? p) && p == "crossing");

        // Roads people drive on: a crossing on one is a road crossing even where the Detail level leaves the road out.
        private static readonly HashSet<string> RoadHighways = new HashSet<string>(StringComparer.Ordinal)
        {
            "motorway", "motorway_link", "trunk", "trunk_link", "primary", "primary_link", "secondary", "secondary_link", "tertiary", "tertiary_link",
            "unclassified", "residential", "living_street", "service", "road", "busway"
        };

        /// <summary>
        /// The crossings mapped on the road nodes of an OpenStreetMap road download: tagged nodes, and
        /// the nodes crossing ways (footway=crossing and the like) share with a road, read with the
        /// way's tags when the node itself says nothing. Nodes of map tiles carry no tags.
        /// </summary>
        internal static IReadOnlyList<CrossingSource> Read(TransportDataset dataset, IEnumerable<TransportWay> selected, MapCoordinateContext context, Func<TransportWay, string> sourceId)
        {
            var roadsByNode = new Dictionary<long, List<string>>();
            foreach (TransportWay way in selected)
            {
                string id = sourceId(way);
                foreach (long node in way.OrderedNodeIds.Distinct())
                {
                    if (!roadsByNode.TryGetValue(node, out List<string>? list)) roadsByNode.Add(node, list = new List<string>());
                    list.Add(id);
                }
            }
            var onRoad = new HashSet<long>(roadsByNode.Keys);
            var crossingWays = new Dictionary<long, (CrossingMarking Marking, long Way)>();
            foreach (TransportWay way in dataset.Ways)
            {
                if (RoadHighways.Contains(way.Semantics.Highway)) { onRoad.UnionWith(way.OrderedNodeIds); continue; }
                var tags = Tags(way.Tags);
                if (!IsCrossingWay(tags)) continue;
                CrossingMarking? marking = Classify(tags);
                if (marking == null) continue;
                foreach (long node in way.OrderedNodeIds)
                    if (!crossingWays.TryGetValue(node, out var known) || way.OsmWayId < known.Way) crossingWays[node] = (marking.Value, way.OsmWayId);
            }
            var result = new List<CrossingSource>();
            foreach (TransportNode node in dataset.Nodes)
            {
                if (!onRoad.Contains(node.OsmNodeId)) continue;
                CrossingMarking? marking = node.Tags.Count == 0 ? null : Classify(Tags(node.Tags));
                string detail = string.Empty;
                if (marking == null && crossingWays.TryGetValue(node.OsmNodeId, out var byWay))
                {
                    marking = byWay.Marking;
                    detail = "from the crossing way osm:way:" + byWay.Way.ToString(CultureInfo.InvariantCulture);
                }
                if (marking == null) continue;
                Cs2HorizontalCoordinate p = context.RealToCS2(node.Coordinate);
                result.Add(new CrossingSource("osm:node:" + node.OsmNodeId.ToString(CultureInfo.InvariantCulture), marking.Value, new RoadPoint(p.X, p.Z),
                    roadsByNode.TryGetValue(node.OsmNodeId, out List<string>? roads) ? roads : (IEnumerable<string>)Array.Empty<string>(), detail));
            }
            return result.OrderBy(s => s.SourceId, StringComparer.Ordinal).ToArray();
        }

        /// <summary>A way people drive on (whatever the Detail level keeps).</summary>
        internal static bool IsRoad(TransportWay way) => RoadHighways.Contains(way.Semantics.Highway);

        private static Dictionary<string, string> Tags(IEnumerable<TransportTag> tags)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (TransportTag t in tags) result[t.Key] = t.Value;
            return result;
        }
    }

    /// <summary>What the Mod does with the game's crosswalk on one road end.</summary>
    public enum CrosswalkChange
    {
        /// <summary>A crossing is mapped: the crosswalk stays (added if the game has none there).</summary>
        Keep,

        /// <summary>The map has no marked crossing there: the game's crosswalk upgrade is removed (Side.RemoveCrosswalk).</summary>
        Remove,

        /// <summary>A marked crossing between junctions: the game's crosswalk upgrade on a road node joining two pieces (Side.AddCrosswalk).</summary>
        Add
    }

    /// <summary>
    /// The crosswalk on one road end at a planned node: the approach to a junction, or one of the two
    /// pieces at a node between junctions. The Mod sets the game's AddCrosswalk / RemoveCrosswalk
    /// on that end of the built road, the vanilla crosswalk upgrade.
    /// </summary>
    public sealed class PlannedCrosswalk
    {
        public PlannedCrosswalk(string endpoint, RoadPoint position, string approachPiece, bool approachEndsAtNode, RoadPoint approachToward, CrosswalkChange change,
            bool midBlock, string feature, string reason, IEnumerable<string> sources)
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            Position = position;
            ApproachPiece = approachPiece ?? throw new ArgumentNullException(nameof(approachPiece));
            ApproachEndsAtNode = approachEndsAtNode;
            ApproachToward = approachToward;
            Change = change;
            MidBlock = midBlock;
            Feature = feature ?? throw new ArgumentNullException(nameof(feature));
            Reason = reason ?? string.Empty;
            Sources = (sources ?? throw new ArgumentNullException(nameof(sources))).ToArray();
        }

        /// <summary>The node's endpoint identity in the Roads plan.</summary>
        public string Endpoint { get; }

        /// <summary>Where the node is; the Mod finds the built node here.</summary>
        public RoadPoint Position { get; }

        /// <summary>The piece id of the planned road whose end it is.</summary>
        public string ApproachPiece { get; }

        /// <summary>True when the piece ends at the node, false when it starts there.</summary>
        public bool ApproachEndsAtNode { get; }

        /// <summary>A point on the piece next to the node: the Mod picks the built road leaving the node toward it.</summary>
        public RoadPoint ApproachToward { get; }

        public CrosswalkChange Change { get; }

        /// <summary>True for a crossing between junctions (a node where two pieces meet).</summary>
        public bool MidBlock { get; }

        /// <summary>The report entry of the junction (or the mid-block crossing).</summary>
        public string Feature { get; }

        /// <summary>Why, for the log line.</summary>
        public string Reason { get; }

        /// <summary>The OpenStreetMap crossing nodes behind it; empty for an approach without one.</summary>
        public IReadOnlyList<string> Sources { get; }
    }

    /// <summary>The crosswalks the Traffic control Layer sets, and what it leaves to the game.</summary>
    public sealed class CrosswalkPlan
    {
        public CrosswalkPlan(IEnumerable<PlannedCrosswalk> approaches, int notMappedApproaches, int junctionsNotMapped)
        {
            Approaches = (approaches ?? throw new ArgumentNullException(nameof(approaches))).ToArray();
            NotMappedApproaches = notMappedApproaches;
            JunctionsNotMapped = junctionsNotMapped;
        }

        public static readonly CrosswalkPlan Empty = new CrosswalkPlan(Array.Empty<PlannedCrosswalk>(), 0, 0);

        /// <summary>Every road end with a decision, in endpoint then piece order.</summary>
        public IReadOnlyList<PlannedCrosswalk> Approaches { get; }

        /// <summary>Junction approaches left to the game: their junction has no mapped crossing at all.</summary>
        public int NotMappedApproaches { get; }

        /// <summary>Junctions with no crossing data at all.</summary>
        public int JunctionsNotMapped { get; }

        public int Count(CrosswalkChange change) => Approaches.Count(a => a.Change == change);
    }

    /// <summary>
    /// Decides per junction approach whether the game's crosswalk stays, from the crossings mapped
    /// in OpenStreetMap. The game (CS2 1.6.4f1, CompositionSelectSystem.GetNodeFlags) puts a
    /// crosswalk on every approach of an intersection whose roads have sidewalks; per road end the
    /// vanilla crosswalk upgrade removes it (CompositionFlags.Side.RemoveCrosswalk) or adds one
    /// (Side.AddCrosswalk), the latter also at a node between two road pieces.
    /// </summary>
    public static class CrosswalkLayer
    {
        public const string Feature = "Crosswalks";
        public const string DeckFeature = "Unmapped crosswalks on bridge decks";
        private const string DeckReason = "removed the game's default crosswalk on a deck over water without a mapped crossing";

        /// <summary>A crossing this close (metres at 1:1; MatchDistance at other scales) to a junction, along one of its roads, is on that approach.</summary>
        public const double ApproachMetres = 30d;

        /// <summary>A crossing at most this far (metres at 1:1; MatchDistance at other scales) from an approach's road belongs to it (a merged carriageway's crossing lies beside the merged road).</summary>
        public const double OnRoadMetres = 12d;

        /// <summary>A crossing this close (metres at 1:1; MatchDistance at other scales) to the junction itself is on every approach of its roads.</summary>
        public const double AtJunctionMetres = 3d;

        /// <summary>A crossing between junctions takes the road node joining two pieces within this many metres at 1:1 (MatchDistance at other scales).</summary>
        public const double MidBlockNodeMetres = 10d;

        public const string NoNodeReason = "a marked crossing between junctions: the game draws a crosswalk there only at a road node joining two pieces, and the plan has none within 10 m (the road is not split for it)";

        public const string NotMappedReason = "no crossing mapped at the junction: the game's own crosswalks stay (not mapped)";

        /// <summary>The one report entry counting the junctions where an alley meets a street with no crossing mapped.</summary>
        public const string AlleyFeature = "crosswalks where alleys meet streets";

        public const string AlleyReason = "an alley (highway=service) meets the road here and no crossing is mapped: the game's crosswalks are removed on every approach";

        /// <summary>
        /// Attaches each crossing to the approach it lies on (the nearest junction within
        /// <see cref="ApproachMetres"/>, the approach whose road passes nearest), then decides per
        /// approach: a marked crossing keeps the crosswalk; an unmarked one or crossing=no removes it;
        /// an approach without a crossing loses its crosswalk when another approach of the junction
        /// has a mapped crossing, and is left to the game otherwise. A marked crossing between
        /// junctions gets the crosswalk at the two-piece road node beside it. At a junction with no
        /// crossing mapped where an alley (<paramref name="alleys"/>: highway=service) meets, every
        /// approach loses its crosswalk (the owner, 2026-11-14: no crosswalks at alleys unless mapped).
        /// </summary>
        public static CrosswalkPlan Attach(RoadsPlan roads, IEnumerable<CrossingSource> sources, double scale, double mapSizeMetres, List<ReportEntry> report,
            IEnumerable<string>? alleys = null)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            if (sources == null) throw new ArgumentNullException(nameof(sources));
            if (report == null) throw new ArgumentNullException(nameof(report));
            var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
            foreach (RoadSubmission s in roads.Submissions)
                foreach ((string endpoint, RoadPoint at, bool atEnd) in new[] { (s.StartEndpoint, s.Start, false), (s.EndEndpoint, s.End, true) })
                {
                    if (!nodes.TryGetValue(endpoint, out Node? n)) nodes.Add(endpoint, n = new Node(endpoint, at));
                    n.Arms.Add(new Arm(s, atEnd));
                }
            var planned = new HashSet<string>(roads.Submissions.Select(s => s.SourceId), StringComparer.Ordinal);
            double near = MatchDistance.At(ApproachMetres, scale), onRoad = MatchDistance.At(OnRoadMetres, scale),
                atJunction = MatchDistance.At(AtJunctionMetres, scale), midBlockNode = MatchDistance.At(MidBlockNodeMetres, scale), half = mapSizeMetres / 2d;
            var grid = new Dictionary<(long, long), List<Node>>();
            foreach (Node n in nodes.Values.Where(n => n.Arms.Count >= 2))
            {
                (long, long) cell = Cell(n.Position, near);
                if (!grid.TryGetValue(cell, out List<Node>? list)) grid.Add(cell, list = new List<Node>());
                list.Add(n);
            }

            var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
            void Skip(string reason) => skipped[reason] = skipped.TryGetValue(reason, out int c) ? c + 1 : 1;
            var midBlock = new List<PlannedCrosswalk>();
            int unmarkedBetween = 0;
            foreach (CrossingSource source in sources.OrderBy(s => s.SourceId, StringComparer.Ordinal))
            {
                if (Math.Abs(source.Position.X) > half || Math.Abs(source.Position.Z) > half) { Skip("a crossing outside the map"); continue; }
                if (source.Roads.Count == 0) { Skip("a crossing on a road the Detail level leaves out"); continue; }
                bool anyRoad = !source.Roads.Any(planned.Contains);
                bool Allowed(Arm a) => anyRoad || source.Roads.Contains(a.Piece.SourceId, StringComparer.Ordinal);

                // The nearest junction with an approach of the crossing's roads passing by it.
                string shoreEndpoint = source.SourceId + ":family:road";
                Node? adjustedShore = null;
                if (source.Marking == CrossingMarking.Marked && roads.AdjustedShoreTransitions.Contains(shoreEndpoint)
                    && nodes.TryGetValue(shoreEndpoint, out Node? shore) && shore.Arms.Any(a => a.Piece.Level == 0 && Allowed(a)))
                    adjustedShore = shore;

                bool attached = false;
                foreach (Node j in adjustedShore != null ? Enumerable.Empty<Node>() : Near(source.Position, near).Where(n => n.Arms.Count >= 3).OrderBy(n => Distance(n.Position, source.Position)).ThenBy(n => n.Endpoint, StringComparer.Ordinal))
                {
                    Arm[] arms = j.Arms.Where(Allowed).ToArray();
                    if (arms.Length == 0) continue;
                    if (Distance(j.Position, source.Position) <= atJunction)
                    {
                        foreach (Arm a in arms) a.Sources.Add(source);
                        attached = true;
                        break;
                    }
                    Arm best = arms.OrderBy(a => CurveDistance(a.Piece, source.Position)).ThenBy(a => a.Piece.PieceId, StringComparer.Ordinal).First();
                    if (CurveDistance(best.Piece, source.Position) > onRoad) continue;
                    best.Sources.Add(source);
                    attached = true;
                    break;
                }
                if (attached) continue;

                // Between junctions: the game draws nothing for an unmarked crossing; a marked one goes on a two-piece node beside it.
                if (source.Marking != CrossingMarking.Marked) { unmarkedBetween++; continue; }
                Node? node = adjustedShore ?? Near(source.Position, near).Where(n => n.Arms.Count == 2 && n.Arms.Any(Allowed) && Distance(n.Position, source.Position) <= midBlockNode)
                    .OrderBy(n => Distance(n.Position, source.Position)).ThenBy(n => n.Endpoint, StringComparer.Ordinal).FirstOrDefault();
                if (node == null) { Skip(NoNodeReason); continue; }
                Arm on = node.Arms.Where(a => Allowed(a) && (adjustedShore == null || a.Piece.Level == 0)).OrderBy(a => a.Piece.PieceId, StringComparer.Ordinal).First();
                string name = on.Piece.Name.Length == 0 ? "an unnamed road" : on.Piece.Name;
                string feature = "crosswalk between junctions on " + name + " (" + source.SourceId + ")";
                if (midBlock.Any(m => m.Endpoint == node.Endpoint)) { Skip("a marked crossing between junctions whose road node already carries another crossing's crosswalk"); continue; }
                string distance = Distance(node.Position, source.Position).ToString("0.0", CultureInfo.InvariantCulture);
                string reason = adjustedShore == null ? "marked crossing " + source.SourceId + " " + distance + " m from the node"
                    : "the marked crossing follows the adjusted shore transition " + distance + " m toward the span";
                midBlock.Add(new PlannedCrosswalk(node.Endpoint, node.Position, on.Piece.PieceId, on.AtEnd, Toward(on.Piece, on.AtEnd), CrosswalkChange.Add, true, feature,
                    reason, new[] { source.SourceId }));
                report.Add(new ReportEntry(adjustedShore == null ? Outcome.Built : Outcome.Approximated, feature, adjustedShore == null ? string.Empty : reason));
            }

            var result = new List<PlannedCrosswalk>();
            int notMapped = 0, junctionsNotMapped = 0, alleyJunctions = 0, deckJunctions = 0;
            var alley = new HashSet<string>(alleys ?? Array.Empty<string>(), StringComparer.Ordinal);
            foreach (Node j in nodes.Values.Where(n => n.Arms.Count >= 3).OrderBy(n => n.Endpoint, StringComparer.Ordinal))
            {
                bool overWater = j.Arms.Any(a => a.Piece.Level > 0 && (a.Piece.UnmappedCrossing != null
                    || a.Piece.Crossings.Any(c => c.Beneath == RoadCrossing.Water)));
                if (j.Arms.All(a => a.Sources.Count == 0))
                {
                    if (overWater)
                    {
                        deckJunctions++;
                        foreach (Arm a in j.Arms.Where(a => a.Piece.Level > 0))
                            result.Add(new PlannedCrosswalk(j.Endpoint, j.Position, a.Piece.PieceId, a.AtEnd, Toward(a.Piece, a.AtEnd), CrosswalkChange.Remove,
                                false, DeckFeature, DeckReason, Array.Empty<string>()));
                        notMapped += j.Arms.Count(a => a.Piece.Level <= 0);
                        continue;
                    }
                    if (!j.Arms.Any(a => alley.Contains(a.Piece.SourceId))) { junctionsNotMapped++; notMapped += j.Arms.Count; continue; }
                    alleyJunctions++;
                    foreach (Arm a in j.Arms.OrderBy(a => a.Piece.PieceId, StringComparer.Ordinal).ThenBy(a => a.AtEnd))
                        result.Add(new PlannedCrosswalk(j.Endpoint, j.Position, a.Piece.PieceId, a.AtEnd, Toward(a.Piece, a.AtEnd), CrosswalkChange.Remove, false, AlleyFeature, AlleyReason, Array.Empty<string>()));
                    continue;
                }
                bool crossingMapped = j.Arms.Any(a => a.Sources.Any(s => s.Marking != CrossingMarking.NoCrossing));
                string[] names = j.Arms.Select(a => a.Piece.Name).Where(n => n.Length != 0).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                string feature = "crosswalks at " + (names.Length == 0 ? "a junction of unnamed roads" : string.Join(" / ", names)) + " ("
                    + string.Join(", ", j.Arms.SelectMany(a => a.Sources).Select(s => s.SourceId).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal)) + ")";
                int kept = 0, removed = 0, left = 0;
                foreach (Arm a in j.Arms.OrderBy(a => a.Piece.PieceId, StringComparer.Ordinal).ThenBy(a => a.AtEnd))
                {
                    CrosswalkChange change;
                    string reason;
                    if (a.Sources.Any(s => s.Marking == CrossingMarking.Marked)) { change = CrosswalkChange.Keep; reason = "marked crossing mapped"; }
                    else if (a.Sources.Any(s => s.Marking == CrossingMarking.Unmarked)) { change = CrosswalkChange.Remove; reason = "the crossing mapped has no markings"; }
                    else if (a.Sources.Count != 0) { change = CrosswalkChange.Remove; reason = "the map says there is no crossing (crossing=no)"; }
                    else if (crossingMapped) { change = CrosswalkChange.Remove; reason = "no crossing mapped on this approach, one is mapped on another"; }
                    else if (overWater && a.Piece.Level > 0) { change = CrosswalkChange.Remove; reason = DeckReason; }
                    else { left++; continue; }
                    if (change == CrosswalkChange.Keep) kept++; else removed++;
                    result.Add(new PlannedCrosswalk(j.Endpoint, j.Position, a.Piece.PieceId, a.AtEnd, Toward(a.Piece, a.AtEnd), change, false, feature, reason, a.Sources.Select(s => s.SourceId)));
                }
                notMapped += left;
                report.Add(new ReportEntry(Outcome.Built, feature, "kept on " + kept.ToString(CultureInfo.InvariantCulture) + " approaches, removed on " + removed.ToString(CultureInfo.InvariantCulture)
                    + (left == 0 ? string.Empty : ", " + left.ToString(CultureInfo.InvariantCulture) + " left to the game (no crossing mapped at the junction, only crossing=no)")));
            }
            if (alleyJunctions != 0) report.Add(new ReportEntry(Outcome.Built, AlleyFeature, AlleyReason, alleyJunctions));
            if (deckJunctions != 0) report.Add(new ReportEntry(Outcome.Built, DeckFeature, DeckReason, deckJunctions));
            if (junctionsNotMapped != 0) report.Add(new ReportEntry(Outcome.Skipped, Feature, NotMappedReason, junctionsNotMapped));
            if (unmarkedBetween != 0)
                report.Add(new ReportEntry(Outcome.Built, UnmarkedFeature,"unmarked or crossing=no: the game draws no crosswalk between junctions either", unmarkedBetween));
            foreach (KeyValuePair<string, int> pair in skipped) report.Add(new ReportEntry(Outcome.Skipped, Feature, pair.Key, pair.Value));
            return new CrosswalkPlan(result.Concat(midBlock).OrderBy(c => c.Endpoint, StringComparer.Ordinal).ThenBy(c => c.ApproachPiece, StringComparer.Ordinal), notMapped, junctionsNotMapped);

            IEnumerable<Node> Near(RoadPoint p, double size)
            {
                (long cx, long cz) = Cell(p, size);
                for (long dx = -1; dx <= 1; dx++)
                    for (long dz = -1; dz <= 1; dz++)
                        if (grid.TryGetValue((cx + dx, cz + dz), out List<Node>? list))
                            foreach (Node n in list) if (Distance(n.Position, p) <= size) yield return n;
            }
        }

        /// <summary>True for a Traffic control report entry about crosswalks.</summary>
        public static bool IsCrosswalkEntry(ReportEntry entry) =>
            entry != null && (entry.Feature == Feature || entry.Feature == UnmarkedFeature
                || entry.Feature == AlleyFeature || entry.Feature == DeckFeature || entry.Feature.StartsWith("crosswalks at ", StringComparison.Ordinal) || entry.Feature.StartsWith("crosswalk between junctions ", StringComparison.Ordinal));

        private const string UnmarkedFeature = "Unmarked crossings between junctions";

        /// <summary>The note counting what was done with the crosswalks.</summary>
        public static string NoteText(CrosswalkPlan plan) =>
            "Crosswalks: " + plan.Count(CrosswalkChange.Keep).ToString(CultureInfo.InvariantCulture) + " approaches kept, "
            + plan.Count(CrosswalkChange.Remove).ToString(CultureInfo.InvariantCulture) + " removed, "
            + plan.NotMappedApproaches.ToString(CultureInfo.InvariantCulture) + " not mapped (left to the game; " + plan.JunctionsNotMapped.ToString(CultureInfo.InvariantCulture)
            + " junctions without crossing data), " + plan.Count(CrosswalkChange.Add).ToString(CultureInfo.InvariantCulture) + " mid-block crosswalks added";

        // The point on a piece next to its end at the node: its control point there, else its other end.
        internal static RoadPoint Toward(RoadSubmission piece, bool atEnd)
        {
            RoadPoint end = atEnd ? piece.End : piece.Start;
            foreach (RoadPoint p in atEnd ? new[] { piece.Control2, piece.Control1, piece.Start } : new[] { piece.Control1, piece.Control2, piece.End })
                if (Distance(p, end) > 0.01) return p;
            return end;
        }

        // Horizontal distance from a point to a piece's bezier, sampled.
        private static double CurveDistance(RoadSubmission s, RoadPoint p)
        {
            const int Steps = 24;
            double best = double.MaxValue;
            RoadPoint previous = s.Start;
            for (int i = 1; i <= Steps; i++)
            {
                double t = i / (double)Steps, u = 1 - t;
                double x = u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X;
                double z = u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z;
                var next = new RoadPoint(x, z);
                best = Math.Min(best, SegmentDistance(previous, next, p));
                previous = next;
            }
            return best;
        }

        private static double SegmentDistance(RoadPoint a, RoadPoint b, RoadPoint p)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, length = dx * dx + dz * dz;
            double t = length <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / length));
            return Distance(new RoadPoint(a.X + t * dx, a.Z + t * dz), p);
        }

        private static (long, long) Cell(RoadPoint p, double size) => ((long)Math.Floor(p.X / size), (long)Math.Floor(p.Z / size));

        private static double Distance(RoadPoint a, RoadPoint b)
        {
            double dx = a.X - b.X, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private sealed class Node
        {
            public Node(string endpoint, RoadPoint position) { Endpoint = endpoint; Position = position; }
            public string Endpoint { get; }
            public RoadPoint Position { get; }
            public List<Arm> Arms { get; } = new List<Arm>();
        }

        private sealed class Arm
        {
            public Arm(RoadSubmission piece, bool atEnd) { Piece = piece; AtEnd = atEnd; }
            public RoadSubmission Piece { get; }
            public bool AtEnd { get; }
            public List<CrossingSource> Sources { get; } = new List<CrossingSource>();
        }
    }
}
