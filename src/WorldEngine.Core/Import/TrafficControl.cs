using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// How a junction is controlled, weakest first: a junction formed from several source nodes
    /// takes the strongest of their controls.
    /// </summary>
    public enum JunctionControl
    {
        /// <summary>No control mapped: the game decides.</summary>
        None = 0,

        /// <summary>Give-way (yield) signs on some approaches. CS2 has no give-way control of its own.</summary>
        GiveWay = 1,

        /// <summary>Stop signs on some approaches. CS2 has no per-approach stop control of its own.</summary>
        Stop = 2,

        /// <summary>A stop sign on every approach.</summary>
        AllWayStop = 3,

        TrafficLights = 4
    }

    /// <summary>What a mapped OpenStreetMap node says about the traffic at it.</summary>
    public enum TrafficControlKind
    {
        /// <summary>highway=traffic_signals.</summary>
        TrafficSignals,

        /// <summary>highway=stop with stop=all.</summary>
        AllWayStop,

        /// <summary>highway=stop without stop=all: a stop sign on one approach.</summary>
        Stop,

        /// <summary>highway=give_way.</summary>
        GiveWay,

        /// <summary>highway=traffic_signals with traffic_signals=crossing: lights for a pedestrian crossing only.</summary>
        CrossingSignals,

        /// <summary>highway=traffic_signals for something other than a junction: emergency, blinker, ramp meter.</summary>
        OtherSignals
    }

    /// <summary>
    /// One traffic signal, stop sign or give-way sign mapped on an OpenStreetMap node of the road
    /// network, kept aside by the Roads Layer before its clean-up drops node tags.
    /// </summary>
    public sealed class TrafficControlSource
    {
        public TrafficControlSource(string sourceId, TrafficControlKind kind, RoadPoint position, IEnumerable<string> roads, string detail = "", bool junctionLeftOut = false)
        {
            SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
            Kind = kind;
            Position = position;
            Roads = (roads ?? throw new ArgumentNullException(nameof(roads))).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToArray();
            Detail = detail ?? string.Empty;
            JunctionLeftOut = junctionLeftOut;
        }

        /// <summary>
        /// True when the node is a junction of the map's roads that the selected roads do not form
        /// (its other roads are left out by the Detail level): its control belongs to that junction,
        /// not to a planned one along the road.
        /// </summary>
        public bool JunctionLeftOut { get; }

        /// <summary>"osm:node:123".</summary>
        public string SourceId { get; }

        public TrafficControlKind Kind { get; }

        /// <summary>Where it is mapped, in CS2 metres from the map centre.</summary>
        public RoadPoint Position { get; }

        /// <summary>The source ids of the roads the Detail level kept that pass through the node; empty when none.</summary>
        public IReadOnlyList<string> Roads { get; }

        /// <summary>The tag value behind <see cref="TrafficControlKind.OtherSignals"/>, for the report.</summary>
        public string Detail { get; }

        /// <summary>
        /// What a node's tags say, or null for a node that controls nothing. Pedestrian crossings
        /// (highway=crossing) are not junction controls and are not read.
        /// </summary>
        public static TrafficControlKind? Classify(IReadOnlyDictionary<string, string> tags, out string detail)
        {
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            detail = string.Empty;
            if (!tags.TryGetValue("highway", out string? highway)) return null;
            switch (highway)
            {
                case "traffic_signals":
                    if (!tags.TryGetValue("traffic_signals", out string? kind)) return TrafficControlKind.TrafficSignals;
                    // A railway level crossing's own signals guard the railway, not a road junction (ticket #80).
                    // Signals on a junction node that is also a tram crossing (railway=level_crossing alone) stay junction lights.
                    if (kind == "level_crossing")
                    {
                        detail = kind;
                        return TrafficControlKind.OtherSignals;
                    }
                    if (kind == "crossing") return TrafficControlKind.CrossingSignals;
                    if (kind == "emergency" || kind == "blinker" || kind == "ramp_meter")
                    {
                        detail = kind;
                        return TrafficControlKind.OtherSignals;
                    }
                    return TrafficControlKind.TrafficSignals;
                case "stop":
                    return tags.TryGetValue("stop", out string? stop) && stop == "all" ? TrafficControlKind.AllWayStop : TrafficControlKind.Stop;
                case "give_way":
                    return TrafficControlKind.GiveWay;
                default:
                    return null;
            }
        }

        /// <summary>
        /// The controls mapped on the nodes of an OpenStreetMap road download, each with its position
        /// and the selected roads through it. Nodes of a dataset read from map tiles carry no tags.
        /// </summary>
        internal static IReadOnlyList<TrafficControlSource> Read(TransportDataset dataset, IEnumerable<TransportWay> selected, MapCoordinateContext context, Func<TransportWay, string> sourceId)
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
            // Road segments meeting at each node, over the map's drivable roads and over the selected ones.
            var all = new Dictionary<long, int>();
            var kept = new Dictionary<long, int>();
            void Count(Dictionary<long, int> into, TransportWay way)
            {
                IReadOnlyList<long> ids = way.OrderedNodeIds;
                for (int i = 0; i < ids.Count; i++) into[ids[i]] = (into.TryGetValue(ids[i], out int n) ? n : 0) + (i > 0 ? 1 : 0) + (i < ids.Count - 1 ? 1 : 0);
            }
            foreach (TransportWay way in dataset.Ways) if (CrossingSource.IsRoad(way)) Count(all, way);
            foreach (TransportWay way in selected) Count(kept, way);
            var result = new List<TrafficControlSource>();
            foreach (TransportNode node in dataset.Nodes)
            {
                if (node.Tags.Count == 0) continue;
                var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (TransportTag t in node.Tags) tags[t.Key] = t.Value;
                TrafficControlKind? kind = Classify(tags, out string detail);
                if (kind == null) continue;
                Cs2HorizontalCoordinate p = context.RealToCS2(node.Coordinate);
                result.Add(new TrafficControlSource("osm:node:" + node.OsmNodeId.ToString(CultureInfo.InvariantCulture), kind.Value, new RoadPoint(p.X, p.Z),
                    roadsByNode.TryGetValue(node.OsmNodeId, out List<string>? roads) ? roads : (IEnumerable<string>)Array.Empty<string>(), detail,
                    junctionLeftOut: all.TryGetValue(node.OsmNodeId, out int degree) && degree >= 3 && (kept.TryGetValue(node.OsmNodeId, out int planned) ? planned : 0) < 3));
            }
            return result.OrderBy(s => s.SourceId, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>The control the Mod sets on one planned junction once the roads are built.</summary>
    public sealed class PlannedJunctionControl
    {
        public PlannedJunctionControl(string endpoint, RoadPoint position, JunctionControl control, int arms, string feature, IEnumerable<string> sources)
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            Position = position;
            Control = control;
            Arms = arms;
            Feature = feature ?? throw new ArgumentNullException(nameof(feature));
            Sources = (sources ?? throw new ArgumentNullException(nameof(sources))).ToArray();
        }

        /// <summary>The junction's endpoint identity in the Roads plan.</summary>
        public string Endpoint { get; }

        /// <summary>Where the planned roads meet; the Mod finds the built node here.</summary>
        public RoadPoint Position { get; }

        public JunctionControl Control { get; }

        /// <summary>How many planned road pieces meet at the junction.</summary>
        public int Arms { get; }

        /// <summary>The junction's entry in the Import report.</summary>
        public string Feature { get; }

        /// <summary>The OpenStreetMap nodes whose controls were attached to the junction.</summary>
        public IReadOnlyList<string> Sources { get; }
    }

    /// <summary>
    /// The Traffic control Layer: lights, all-way stops and the absence of lights where
    /// OpenStreetMap maps stop or give-way signs, per planned junction. Junctions with no data are
    /// left to the game.
    /// </summary>
    public sealed class TrafficControlPlan
    {
        public TrafficControlPlan(IEnumerable<PlannedJunctionControl> junctions, int junctionsWithoutData, IEnumerable<PlannedTurnBan>? turnBans = null, CrosswalkPlan? crosswalks = null)
        {
            Junctions = (junctions ?? throw new ArgumentNullException(nameof(junctions))).ToArray();
            JunctionsWithoutData = junctionsWithoutData;
            TurnBans = (turnBans ?? Array.Empty<PlannedTurnBan>()).ToArray();
            Crosswalks = crosswalks ?? CrosswalkPlan.Empty;
        }

        /// <summary>The crosswalks kept, removed and added per road end from OpenStreetMap crossings (ticket #80).</summary>
        public CrosswalkPlan Crosswalks { get; }

        /// <summary>The turns banned per approach from OpenStreetMap turn restrictions, in endpoint order.</summary>
        public IReadOnlyList<PlannedTurnBan> TurnBans { get; }

        /// <summary>Every planned junction with a mapped control, in endpoint order.</summary>
        public IReadOnlyList<PlannedJunctionControl> Junctions { get; }

        /// <summary>Planned junctions with no mapped control: the game chooses theirs.</summary>
        public int JunctionsWithoutData { get; }

        public int Count(JunctionControl control) => Junctions.Count(j => j.Control == control);
    }

    /// <summary>Attaches mapped controls to planned junctions and reports the result.</summary>
    public static class TrafficControlLayer
    {
        /// <summary>
        /// A control mapped on the approach to a junction (at the stop line, common in Europe) belongs
        /// to the nearest junction on its road within this many metres at 1:1 (MatchDistance at other scales).
        /// </summary>
        public const double SnapMetres = 35d;

        /// <summary>
        /// A control this close to a junction (metres at 1:1; MatchDistance at other scales) belongs to it whatever road it is
        /// mapped on: the clean-up may have moved the junction onto another source road.
        /// </summary>
        public const double NearMetres = 12d;

        private const string Feature = "Traffic control";

        /// <summary>Why a source attached to no junction, for a signal on its own: probably a mid-block crossing.</summary>
        public const string NoJunctionReason = "no junction within 35 m along its road (a signal or sign away from junctions, such as a mid-block crossing)";

        /// <summary>Why a control on a junction the plan does not form attached to no junction (ticket #80).</summary>
        public const string JunctionLeftOutReason = "on a junction whose crossing roads the Detail level leaves out, so it controls no planned junction";

        internal static TrafficControlPlan? Plan(bool roadsRequested, RoadsPlan? roads, double scale, double mapSizeMetres, List<ReportEntry> report, List<string> notes)
        {
            if (!roadsRequested)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "traffic control needs the Roads Layer, which was not selected"));
                return null;
            }
            if (roads == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "no roads were planned, so there are no junctions to control"));
                return null;
            }
            if (roads.Source == RoadSource.MapTiles)
            {
                int junctions = Junctions(roads).Count;
                report.Add(new ReportEntry(Outcome.Skipped, Feature,
                    "the roads came from map tiles, which carry no traffic signal or stop sign data; the game chooses the control of all "
                    + junctions.ToString(CultureInfo.InvariantCulture) + " junctions"));
                notes.Add(NoteText(0, 0, 0, 0, junctions));
                notes.Add("Crosswalks: map tiles carry no crossing data, so the game's own crosswalks stay at all " + junctions.ToString(CultureInfo.InvariantCulture) + " junctions (not mapped)");
                return null;
            }
            TrafficControlPlan controls = Attach(roads, roads.ControlSources, scale, mapSizeMetres, report);
            int before = report.Count;
            IReadOnlyList<PlannedTurnBan> bans = TurnRestrictionLayer.Attach(roads, roads.RestrictionSources, scale, mapSizeMetres, report);
            CrosswalkPlan crosswalks = CrosswalkLayer.Attach(roads, roads.CrossingSources, scale, mapSizeMetres, report, roads.AlleySources);
            var plan = new TrafficControlPlan(controls.Junctions, controls.JunctionsWithoutData, bans, crosswalks);
            notes.Add(NoteText(plan.Count(JunctionControl.TrafficLights), plan.Count(JunctionControl.AllWayStop), plan.Count(JunctionControl.Stop),
                plan.Count(JunctionControl.GiveWay), plan.JunctionsWithoutData));
            List<ReportEntry> turns = report.Skip(before).ToList();
            notes.Add("Turn restrictions: " + turns.Count(e => e.Outcome == Outcome.Built).ToString(CultureInfo.InvariantCulture) + " built, "
                + turns.Count(e => e.Outcome == Outcome.Approximated).ToString(CultureInfo.InvariantCulture) + " approximated, "
                + turns.Where(e => e.Outcome == Outcome.Skipped).Sum(e => e.Count).ToString(CultureInfo.InvariantCulture)
                + " skipped, as the game's left, right and straight-on turn bans on " + bans.Count.ToString(CultureInfo.InvariantCulture)
                + " approaches (CS2 has no U-turn ban, no per-approach stop or give-way sign and no lane connections of its own)");
            notes.Add(CrosswalkLayer.NoteText(crosswalks));
            return plan;
        }

        /// <summary>
        /// Attaches each source to the nearest planned junction on one of its roads within
        /// <see cref="SnapMetres"/> (at other scales <see cref="MatchDistance"/>); a source on roads the plan no longer has
        /// (merged into another carriageway, say) takes the nearest junction of any road; failing both,
        /// a junction of any road within <see cref="NearMetres"/> takes it. A junction
        /// takes the strongest control attached to it; stop signs attached from as many nodes as
        /// the junction has arms make an all-way stop. Adds one report entry per controlled junction
        /// and one per reason a group of sources attached to none.
        /// </summary>
        public static TrafficControlPlan Attach(RoadsPlan roads, IEnumerable<TrafficControlSource> sources, double scale, double mapSizeMetres, List<ReportEntry> report)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            if (sources == null) throw new ArgumentNullException(nameof(sources));
            if (report == null) throw new ArgumentNullException(nameof(report));
            Dictionary<string, Junction> junctions = Junctions(roads);
            var planned = new HashSet<string>(roads.Submissions.Select(s => s.SourceId), StringComparer.Ordinal);
            double bound = MatchDistance.At(SnapMetres, scale), near = MatchDistance.At(NearMetres, scale), half = mapSizeMetres / 2d;
            var grid = new Dictionary<(long, long), List<Junction>>();
            foreach (Junction j in junctions.Values)
            {
                (long, long) cell = Cell(j.Position, bound);
                if (!grid.TryGetValue(cell, out List<Junction>? list)) grid.Add(cell, list = new List<Junction>());
                list.Add(j);
            }

            var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
            void Skip(string reason) => skipped[reason] = skipped.TryGetValue(reason, out int n) ? n + 1 : 1;
            foreach (TrafficControlSource source in sources.OrderBy(s => s.SourceId, StringComparer.Ordinal))
            {
                string what = What(source.Kind);
                if (source.Kind == TrafficControlKind.CrossingSignals) { Skip(what + ": lights for a pedestrian crossing only, not a junction control"); continue; }
                if (source.Kind == TrafficControlKind.OtherSignals) { Skip(what + " (" + source.Detail + "): not a junction control"); continue; }
                if (Math.Abs(source.Position.X) > half || Math.Abs(source.Position.Z) > half) { Skip(what + ": outside the map"); continue; }
                if (source.Roads.Count == 0) { Skip(what + ": on roads the Detail level leaves out"); continue; }
                bool anyRoad = !source.Roads.Any(planned.Contains);
                // The nearest junction on its own roads; failing that, one right beside it on any road
                // (a junction the clean-up moved onto a merged carriageway, for example). A control on
                // a junction of the map the plan does not form belongs to that junction alone.
                Junction? best = source.JunctionLeftOut ? Nearest(source, near, _ => true)
                    : Nearest(source, bound, j => anyRoad || source.Roads.Any(j.Roads.Contains)) ?? Nearest(source, near, _ => true);
                if (best == null && source.JunctionLeftOut) { Skip(what + ": " + JunctionLeftOutReason); continue; }
                if (best == null) { Skip(what + ": " + NoJunctionReason); continue; }
                best.Sources.Add(source);
            }

            Junction? Nearest(TrafficControlSource source, double within, Func<Junction, bool> allowed)
            {
                Junction? best = null;
                double bestDistance = double.MaxValue;
                (long cx, long cz) = Cell(source.Position, bound);
                for (long dx = -1; dx <= 1; dx++)
                    for (long dz = -1; dz <= 1; dz++)
                    {
                        if (!grid.TryGetValue((cx + dx, cz + dz), out List<Junction>? list)) continue;
                        foreach (Junction j in list)
                        {
                            if (!allowed(j)) continue;
                            double d = Distance(j.Position, source.Position);
                            if (d > within) continue;
                            if (d < bestDistance || (d == bestDistance && best != null && string.CompareOrdinal(j.Endpoint, best.Endpoint) < 0)) { best = j; bestDistance = d; }
                        }
                    }
                return best;
            }

            var result = new List<PlannedJunctionControl>();
            int withoutData = 0;
            foreach (Junction j in junctions.Values.OrderBy(j => j.Endpoint, StringComparer.Ordinal))
            {
                if (j.Sources.Count == 0) { withoutData++; continue; }
                JunctionControl control = j.Sources.Select(s => ControlOf(s.Kind)).Max();
                // Stop signs on every approach, each mapped on its own node: an all-way stop.
                if (control == JunctionControl.Stop && j.Sources.Count(s => s.Kind == TrafficControlKind.Stop) >= j.Arms) control = JunctionControl.AllWayStop;
                string feature = FeatureName(control, j);
                result.Add(new PlannedJunctionControl(j.Endpoint, j.Position, control, j.Arms, feature, j.Sources.Select(s => s.SourceId)));
                report.Add(control == JunctionControl.TrafficLights || control == JunctionControl.AllWayStop
                    ? new ReportEntry(Outcome.Built, feature, string.Empty)
                    : new ReportEntry(Outcome.Approximated, feature, (control == JunctionControl.Stop ? "stop signs on some approaches" : "give-way signs")
                        + ": CS2 cannot sign one approach (it makes the smaller road give way, by speed limit and lanes), so the junction gets no traffic lights and the game places its own priority signs"));
            }
            foreach (KeyValuePair<string, int> pair in skipped)
            {
                int colon = pair.Key.IndexOf(": ", StringComparison.Ordinal);
                report.Add(new ReportEntry(Outcome.Skipped, pair.Key.Substring(0, colon), pair.Key.Substring(colon + 2), pair.Value));
            }
            return new TrafficControlPlan(result, withoutData);
        }

        /// <summary>
        /// The report after the Mod set the controls: junctions it could not find in the game, or
        /// whose change the game refused, are skipped with the reason; a note counts them.
        /// </summary>
        public static ImportReport WithTrafficControlApplied(this ImportReport report, TrafficControlPlan plan, IReadOnlyDictionary<PlannedJunctionControl, string> notApplied,
            IReadOnlyDictionary<PlannedTurnBan, string>? bansNotApplied = null, IReadOnlyDictionary<PlannedCrosswalk, string>? crosswalksNotApplied = null)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (notApplied == null) throw new ArgumentNullException(nameof(notApplied));
            bansNotApplied ??= new Dictionary<PlannedTurnBan, string>();
            crosswalksNotApplied ??= new Dictionary<PlannedCrosswalk, string>();
            if (notApplied.Count == 0 && bansNotApplied.Count == 0 && crosswalksNotApplied.Count == 0) return report;
            var byFeature = notApplied.ToDictionary(p => p.Key.Feature, p => p.Value, StringComparer.Ordinal);
            foreach (KeyValuePair<PlannedTurnBan, string> ban in bansNotApplied)
                foreach (string feature in ban.Key.Features) byFeature[feature] = ban.Value;
            // A junction's crosswalks: approximated when some approaches were not set, skipped when none was.
            var crosswalks = new Dictionary<string, ReportEntry>(StringComparer.Ordinal);
            foreach (IGrouping<string, KeyValuePair<PlannedCrosswalk, string>> g in crosswalksNotApplied.GroupBy(p => p.Key.Feature, StringComparer.Ordinal))
            {
                int total = plan.Crosswalks.Approaches.Count(a => a.Feature == g.Key);
                int failed = g.Count();
                string reasons = string.Join("; ", g.Select(p => p.Value).Distinct(StringComparer.Ordinal));
                crosswalks[g.Key] = failed >= total
                    ? new ReportEntry(Outcome.Skipped, g.Key, reasons)
                    : new ReportEntry(Outcome.Approximated, g.Key, failed.ToString(CultureInfo.InvariantCulture) + " of " + total.ToString(CultureInfo.InvariantCulture) + " approaches not as mapped: " + reasons);
            }
            var notes = new List<string>();
            if (notApplied.Count != 0) notes.Add(notApplied.Count.ToString(CultureInfo.InvariantCulture) + " junction controls not applied: " + Reasons(notApplied.Values));
            if (bansNotApplied.Count != 0) notes.Add(bansNotApplied.Count.ToString(CultureInfo.InvariantCulture) + " turn bans not applied: " + Reasons(bansNotApplied.Values));
            if (crosswalksNotApplied.Count != 0) notes.Add(crosswalksNotApplied.Count.ToString(CultureInfo.InvariantCulture) + " crosswalks not applied: " + Reasons(crosswalksNotApplied.Values));
            return new ImportReport(report.Layers.Select(layer => layer.Layer != Layer.TrafficControl ? layer : new LayerReport(Layer.TrafficControl,
                layer.Entries.Select(e => e.Outcome == Outcome.Skipped ? e
                    : byFeature.TryGetValue(e.Feature, out string? reason) ? new ReportEntry(Outcome.Skipped, e.Feature, reason)
                    : crosswalks.TryGetValue(e.Feature, out ReportEntry? crosswalk) ? crosswalk : e),
                layer.Notes.Concat(notes))));
        }

        private static string Reasons(IEnumerable<string> reasons) =>
            string.Join(", ", reasons.GroupBy(r => r, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Count().ToString(CultureInfo.InvariantCulture) + " " + g.Key));

        private static string NoteText(int lights, int allWay, int stop, int giveWay, int none) =>
            "Junctions: " + lights.ToString(CultureInfo.InvariantCulture) + " with traffic lights, " + allWay.ToString(CultureInfo.InvariantCulture) + " all-way stops, "
            + stop.ToString(CultureInfo.InvariantCulture) + " with stop signs on some approaches, " + giveWay.ToString(CultureInfo.InvariantCulture) + " with give-way signs, "
            + none.ToString(CultureInfo.InvariantCulture) + " with no data (the game chooses)";

        private static JunctionControl ControlOf(TrafficControlKind kind)
        {
            switch (kind)
            {
                case TrafficControlKind.TrafficSignals: return JunctionControl.TrafficLights;
                case TrafficControlKind.AllWayStop: return JunctionControl.AllWayStop;
                case TrafficControlKind.Stop: return JunctionControl.Stop;
                case TrafficControlKind.GiveWay: return JunctionControl.GiveWay;
                default: return JunctionControl.None;
            }
        }

        private static string What(TrafficControlKind kind)
        {
            switch (kind)
            {
                case TrafficControlKind.TrafficSignals: return "Traffic signals";
                case TrafficControlKind.AllWayStop: return "All-way stop signs";
                case TrafficControlKind.Stop: return "Stop signs";
                case TrafficControlKind.GiveWay: return "Give-way signs";
                case TrafficControlKind.CrossingSignals: return "Crossing signals";
                default: return "Other signals";
            }
        }

        private static string FeatureName(JunctionControl control, Junction j)
        {
            string what = control == JunctionControl.TrafficLights ? "traffic lights" : control == JunctionControl.AllWayStop ? "all-way stop"
                : control == JunctionControl.Stop ? "stop signs" : "give-way signs";
            string[] names = j.Names.Where(n => n.Length != 0).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            return what + " at " + (names.Length == 0 ? "a junction of unnamed roads" : string.Join(" / ", names)) + " ("
                + string.Join(", ", j.Sources.Select(s => s.SourceId).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal)) + ")";
        }

        // Endpoints where three or more planned pieces meet.
        private static Dictionary<string, Junction> Junctions(RoadsPlan roads)
        {
            var ends = new Dictionary<string, Junction>(StringComparer.Ordinal);
            void Add(string endpoint, RoadPoint at, RoadSubmission s)
            {
                if (!ends.TryGetValue(endpoint, out Junction? j)) ends.Add(endpoint, j = new Junction(endpoint, at));
                j.Arms++;
                j.Roads.Add(s.SourceId);
                j.Names.Add(s.Name);
            }
            foreach (RoadSubmission s in roads.Submissions)
            {
                Add(s.StartEndpoint, s.Start, s);
                Add(s.EndEndpoint, s.End, s);
            }
            return ends.Values.Where(j => j.Arms >= 3).ToDictionary(j => j.Endpoint, StringComparer.Ordinal);
        }

        private static (long, long) Cell(RoadPoint p, double size) => ((long)Math.Floor(p.X / size), (long)Math.Floor(p.Z / size));

        private static double Distance(RoadPoint a, RoadPoint b)
        {
            double dx = a.X - b.X, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private sealed class Junction
        {
            public Junction(string endpoint, RoadPoint position) { Endpoint = endpoint; Position = position; }
            public string Endpoint { get; }
            public RoadPoint Position { get; }
            public int Arms { get; set; }
            public HashSet<string> Roads { get; } = new HashSet<string>(StringComparer.Ordinal);
            public List<string> Names { get; } = new List<string>();
            public List<TrafficControlSource> Sources { get; } = new List<TrafficControlSource>();
        }
    }
}
