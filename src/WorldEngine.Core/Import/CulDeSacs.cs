using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>What OpenStreetMap maps at the end of a road for turning round.</summary>
    public enum TurningPlaceKind
    {
        /// <summary>highway=turning_circle: a paved widening at the road end.</summary>
        Circle,

        /// <summary>highway=turning_loop: a loop of road round an island (grass or trees).</summary>
        Loop
    }

    /// <summary>The game's cul-de-sac object sizes, smallest first (CulDeSacSmall.. CulDeSacXL).</summary>
    public enum CulDeSacSize
    {
        Small,
        Medium,
        Large,
        XL
    }

    /// <summary>
    /// One turning circle or turning loop mapped on an OpenStreetMap node of the road network, kept
    /// aside by the Roads Layer before its clean-up drops node tags.
    /// </summary>
    public sealed class TurningPlaceSource
    {
        public TurningPlaceSource(string sourceId, TurningPlaceKind kind, RoadPoint position, IEnumerable<string> roads, double? diameterMetres = null)
        {
            SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
            Kind = kind;
            Position = position;
            Roads = (roads ?? throw new ArgumentNullException(nameof(roads))).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToArray();
            DiameterMetres = diameterMetres;
        }

        /// <summary>"osm:node:123".</summary>
        public string SourceId { get; }

        public TurningPlaceKind Kind { get; }

        /// <summary>Where it is mapped, in CS2 metres from the map centre.</summary>
        public RoadPoint Position { get; }

        /// <summary>The source ids of the roads the Detail level kept that pass through the node; empty when none.</summary>
        public IReadOnlyList<string> Roads { get; }

        /// <summary>The mapped diameter (OpenStreetMap diameter=*) in real-world metres, or null when not mapped.</summary>
        public double? DiameterMetres { get; }

        /// <summary>What a node's tags say, or null for a node that is no turning place.</summary>
        public static TurningPlaceKind? Classify(IReadOnlyDictionary<string, string> tags)
        {
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            if (!tags.TryGetValue("highway", out string? highway)) return null;
            if (highway == "turning_circle") return TurningPlaceKind.Circle;
            if (highway == "turning_loop") return TurningPlaceKind.Loop;
            return null;
        }

        /// <summary>A diameter=* value in metres ("30", "30 m"), or null when absent or not a plain metre value.</summary>
        public static double? ParseDiameter(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string v = value!.Trim();
            if (v.EndsWith("m", StringComparison.Ordinal)) v = v.Substring(0, v.Length - 1).Trim();
            return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 0 && d < 200 ? d : (double?)null;
        }

        /// <summary>The turning places mapped on the nodes of an OpenStreetMap road download.</summary>
        internal static IReadOnlyList<TurningPlaceSource> Read(TransportDataset dataset, IEnumerable<TransportWay> selected, MapCoordinateContext context, Func<TransportWay, string> sourceId)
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
            var result = new List<TurningPlaceSource>();
            foreach (TransportNode node in dataset.Nodes)
            {
                if (node.Tags.Count == 0) continue;
                var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (TransportTag t in node.Tags) tags[t.Key] = t.Value;
                TurningPlaceKind? kind = Classify(tags);
                if (kind == null) continue;
                Cs2HorizontalCoordinate p = context.RealToCS2(node.Coordinate);
                result.Add(new TurningPlaceSource("osm:node:" + node.OsmNodeId.ToString(CultureInfo.InvariantCulture), kind.Value, new RoadPoint(p.X, p.Z),
                    roadsByNode.TryGetValue(node.OsmNodeId, out List<string>? roads) ? roads : (IEnumerable<string>)Array.Empty<string>(),
                    ParseDiameter(tags.TryGetValue("diameter", out string? d) ? d : null)));
            }
            return result.OrderBy(s => s.SourceId, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>The turning circle the Mod places on one planned road end once the roads are built.</summary>
    public sealed class PlannedCulDeSac : IPlannedNodeObject
    {
        public PlannedCulDeSac(string endpoint, RoadPoint position, TurningPlaceKind kind, CulDeSacSize size, double radiusMetres, string roadPrefabId, string feature, string source)
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            Position = position;
            Kind = kind;
            Size = size;
            RadiusMetres = radiusMetres;
            RoadPrefabId = roadPrefabId ?? throw new ArgumentNullException(nameof(roadPrefabId));
            Feature = feature ?? throw new ArgumentNullException(nameof(feature));
            Source = source ?? throw new ArgumentNullException(nameof(source));
        }

        /// <summary>The road end's endpoint identity in the Roads plan.</summary>
        public string Endpoint { get; }

        /// <summary>Where the planned road ends; the Mod finds the built dead-end node here.</summary>
        public RoadPoint Position { get; }

        public TurningPlaceKind Kind { get; }

        /// <summary>The game's object size for <see cref="RadiusMetres"/>.</summary>
        public CulDeSacSize Size { get; }

        /// <summary>The turning circle's planned outer radius in CS2 metres.</summary>
        public double RadiusMetres { get; }

        /// <summary>The road type of the road that ends here.</summary>
        public string RoadPrefabId { get; }

        /// <summary>The cul-de-sac's entry in the Import report.</summary>
        public string Feature { get; }

        /// <summary>The OpenStreetMap node mapping the turning place.</summary>
        public string Source { get; }

        /// <summary>
        /// The game's cul-de-sac objects to try, best first: the planned size in the style that fits
        /// (01 asphalt for a turning circle; 02 grass and 03 trees, islands, for a turning loop),
        /// then smaller sizes, then larger ones. The game ships no asphalt XL.
        /// </summary>
        public IReadOnlyList<string> PrefabCandidates()
        {
            string[] styles = Kind == TurningPlaceKind.Circle ? new[] { "01" } : new[] { "02", "03" };
            var sizes = new List<CulDeSacSize>();
            for (int s = (int)Size; s >= 0; s--) sizes.Add((CulDeSacSize)s);
            for (int s = (int)Size + 1; s <= (int)CulDeSacSize.XL; s++) sizes.Add((CulDeSacSize)s);
            return sizes.SelectMany(size => styles.Select(style => "CulDeSac" + size + style)).ToArray();
        }
    }

    /// <summary>The Cul-de-sacs Layer: the turning circles to place on planned road ends.</summary>
    public sealed class CulDeSacsPlan
    {
        public CulDeSacsPlan(IEnumerable<PlannedCulDeSac> culDeSacs, int plainDeadEnds)
        {
            CulDeSacs = (culDeSacs ?? throw new ArgumentNullException(nameof(culDeSacs))).ToArray();
            PlainDeadEnds = plainDeadEnds;
        }

        /// <summary>Every planned turning circle, in endpoint order.</summary>
        public IReadOnlyList<PlannedCulDeSac> CulDeSacs { get; }

        /// <summary>Planned road ends with no mapped turning place: they stay plain dead ends.</summary>
        public int PlainDeadEnds { get; }

        public int Count(TurningPlaceKind kind) => CulDeSacs.Count(c => c.Kind == kind);
    }

    /// <summary>Attaches mapped turning circles and loops to planned road ends and reports the result.</summary>
    public static class CulDeSacsLayer
    {
        /// <summary>A turning place belongs to the nearest planned road end on its road within this many metres at 1:1 (MatchDistance at other scales).</summary>
        public const double SnapMetres = 25d;

        /// <summary>A turning place this close to a road end (metres at 1:1; MatchDistance at other scales) belongs to it whatever road it is mapped on.</summary>
        public const double NearMetres = 8d;

        /// <summary>
        /// The real-world radius of a turning circle whose size is not mapped: 12 m, a common
        /// residential turnaround (a 24 m paved circle).
        /// </summary>
        public const double DefaultRadiusMetres = 12d;

        private const string Feature = "Cul-de-sacs";

        /// <summary>Why a turning place attached to no road end.</summary>
        public const string NoRoadEndReason = "no planned road end within 25 m along its road (the road carries on past it, or its end was left out)";

        internal static CulDeSacsPlan? Plan(bool roadsRequested, RoadsPlan? roads, RoadCatalogue? catalogue, double scale, double mapSizeMetres, List<ReportEntry> report, List<string> notes)
        {
            if (!roadsRequested)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "cul-de-sacs need the Roads Layer, which was not selected"));
                return null;
            }
            if (roads == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "no roads were planned, so there are no road ends"));
                return null;
            }
            if (roads.Source == RoadSource.MapTiles)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the roads came from map tiles, which carry no turning circle data; every road end stays a plain dead end"));
                return null;
            }
            CulDeSacsPlan plan = Attach(roads, roads.TurningSources, catalogue, scale, mapSizeMetres, report);
            notes.Add(NoteText(plan));
            return plan;
        }

        /// <summary>
        /// Attaches each turning place to the nearest planned road end on one of its roads within
        /// <see cref="SnapMetres"/> (at other scales <see cref="MatchDistance"/>); failing that, a road end of any road within
        /// <see cref="NearMetres"/>. A road end is an endpoint of exactly one planned ground-level
        /// piece that is not a cut at the map edge. One turning circle per road end; a loop wins over
        /// a circle. Adds one Built entry per planned cul-de-sac and one Skipped entry per reason.
        /// </summary>
        public static CulDeSacsPlan Attach(RoadsPlan roads, IEnumerable<TurningPlaceSource> sources, RoadCatalogue? catalogue, double scale, double mapSizeMetres, List<ReportEntry> report)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            if (sources == null) throw new ArgumentNullException(nameof(sources));
            if (report == null) throw new ArgumentNullException(nameof(report));
            List<RoadEnd> ends = RoadEnds(roads);
            var planned = new HashSet<string>(roads.Submissions.Select(s => s.SourceId), StringComparer.Ordinal);
            double bound = MatchDistance.At(SnapMetres, scale), near = MatchDistance.At(NearMetres, scale), half = mapSizeMetres / 2d;

            var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
            void Skip(string reason) => skipped[reason] = skipped.TryGetValue(reason, out int n) ? n + 1 : 1;
            // Loops first, so a loop wins a road end mapped with both.
            foreach (TurningPlaceSource source in sources.OrderBy(s => s.Kind == TurningPlaceKind.Loop ? 0 : 1).ThenBy(s => s.SourceId, StringComparer.Ordinal))
            {
                string what = What(source.Kind);
                if (Math.Abs(source.Position.X) > half || Math.Abs(source.Position.Z) > half) { Skip(what + ": outside the map"); continue; }
                if (source.Roads.Count == 0) { Skip(what + ": on roads the Detail level leaves out"); continue; }
                bool anyRoad = !source.Roads.Any(planned.Contains);
                RoadEnd? best = Nearest(source, bound, e => anyRoad || source.Roads.Contains(e.Road.SourceId))
                    ?? Nearest(source, near, _ => true);
                if (best == null) { Skip(what + ": " + NoRoadEndReason); continue; }
                if (best.Source != null) { Skip(what + ": another turning place is already planned on the same road end"); continue; }
                best.Source = source;
            }

            RoadEnd? Nearest(TurningPlaceSource source, double within, Func<RoadEnd, bool> allowed)
            {
                RoadEnd? result = null;
                double bestDistance = double.MaxValue;
                foreach (RoadEnd e in ends)
                {
                    if (!allowed(e)) continue;
                    double d = Distance(e.Position, source.Position);
                    if (d > within || d >= bestDistance) continue;
                    result = e; bestDistance = d;
                }
                return result;
            }

            var result = new List<PlannedCulDeSac>();
            int plain = 0;
            foreach (RoadEnd e in ends)
            {
                if (e.Source == null) { plain++; continue; }
                double width = catalogue?.Types.FirstOrDefault(t => t.PrefabId == e.Road.PrefabId)?.WidthMeters ?? 8d;
                double radius = Radius(e.Source.DiameterMetres, width);
                CulDeSacSize size = SizeFor(radius);
                string name = e.Road.Name.Length == 0 ? "an unnamed road" : e.Road.Name;
                string feature = What(e.Source.Kind).ToLowerInvariant() + " (" + size + ") at the end of " + name + " (" + e.Source.SourceId + ")";
                result.Add(new PlannedCulDeSac(e.Endpoint, e.Position, e.Source.Kind, size, radius, e.Road.PrefabId, feature, e.Source.SourceId));
                report.Add(e.Source.DiameterMetres.HasValue
                    ? new ReportEntry(Outcome.Built, feature, string.Empty)
                    : new ReportEntry(Outcome.Approximated, feature, "its size is not mapped: the game's " + size + " cul-de-sac fits a "
                        + (2 * DefaultRadiusMetres).ToString("0", CultureInfo.InvariantCulture) + " m residential turning circle on this road"));
            }
            foreach (KeyValuePair<string, int> pair in skipped)
            {
                int colon = pair.Key.IndexOf(": ", StringComparison.Ordinal);
                report.Add(new ReportEntry(Outcome.Skipped, pair.Key.Substring(0, colon), pair.Key.Substring(colon + 2), pair.Value));
            }
            return new CulDeSacsPlan(result, plain);
        }

        /// <summary>
        /// The turning circle's outer radius in CS2 metres: half the mapped diameter, or
        /// <see cref="DefaultRadiusMetres"/>; never less than the road's half width plus 3 m, so a car
        /// can turn. Not times the Import scale: the circle is paved road for the road's own (unscaled)
        /// width and the game's cul-de-sac objects come in fixed sizes (<see cref="SizeFor"/>), so a
        /// 24 m circle stays Medium at 50% and at 200% alike.
        /// </summary>
        public static double Radius(double? diameterMetres, double roadWidthMetres) =>
            Math.Max(diameterMetres.HasValue ? diameterMetres.Value / 2d : DefaultRadiusMetres, roadWidthMetres / 2d + 3d);

        /// <summary>The game's cul-de-sac size for an outer radius in CS2 metres.</summary>
        public static CulDeSacSize SizeFor(double radiusMetres) =>
            radiusMetres < 10d ? CulDeSacSize.Small : radiusMetres < 13d ? CulDeSacSize.Medium : radiusMetres < 16d ? CulDeSacSize.Large : CulDeSacSize.XL;

        /// <summary>
        /// The report after the Mod placed the cul-de-sacs: those it could not place are skipped with
        /// the reason (the road end stays a plain dead end); a note counts them.
        /// </summary>
        public static ImportReport WithCulDeSacsApplied(this ImportReport report, CulDeSacsPlan plan, IReadOnlyDictionary<PlannedCulDeSac, string> notApplied)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (notApplied == null) throw new ArgumentNullException(nameof(notApplied));
            if (notApplied.Count == 0) return report;
            var byFeature = notApplied.ToDictionary(p => p.Key.Feature, p => p.Value, StringComparer.Ordinal);
            string note = notApplied.Count.ToString(CultureInfo.InvariantCulture) + " cul-de-sacs not placed (plain dead ends left): "
                + string.Join(", ", notApplied.Values.GroupBy(r => r, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Count().ToString(CultureInfo.InvariantCulture) + " " + g.Key));
            return new ImportReport(report.Layers.Select(layer => layer.Layer != Layer.CulDeSacs ? layer : new LayerReport(Layer.CulDeSacs,
                layer.Entries.Select(e => e.Outcome != Outcome.Skipped && byFeature.TryGetValue(e.Feature, out string? reason)
                    ? new ReportEntry(Outcome.Skipped, e.Feature, reason + "; the road end stays a plain dead end") : e),
                layer.Notes.Append(note))));
        }

        private static string NoteText(CulDeSacsPlan plan) =>
            "Road ends: " + plan.Count(TurningPlaceKind.Circle).ToString(CultureInfo.InvariantCulture) + " turning circles, "
            + plan.Count(TurningPlaceKind.Loop).ToString(CultureInfo.InvariantCulture) + " turning loops, "
            + plan.PlainDeadEnds.ToString(CultureInfo.InvariantCulture) + " plain dead ends (no turning place mapped)";

        private static string What(TurningPlaceKind kind) => kind == TurningPlaceKind.Circle ? "Turning circle" : "Turning loop";

        // Endpoints of exactly one planned piece at ground level, not cut at the map edge.
        private static List<RoadEnd> RoadEnds(RoadsPlan roads)
        {
            var uses = new Dictionary<string, List<(RoadSubmission Piece, RoadPoint At)>>(StringComparer.Ordinal);
            void Add(string endpoint, RoadPoint at, RoadSubmission s)
            {
                if (!uses.TryGetValue(endpoint, out var list)) uses.Add(endpoint, list = new List<(RoadSubmission, RoadPoint)>());
                list.Add((s, at));
            }
            foreach (RoadSubmission s in roads.Submissions)
            {
                Add(s.StartEndpoint, s.Start, s);
                Add(s.EndEndpoint, s.End, s);
            }
            var mapEdge = new HashSet<string>(roads.MapEdgeEnds.Select(m => m.Endpoint), StringComparer.Ordinal);
            return uses.Where(p => p.Value.Count == 1 && p.Value[0].Piece.Level == 0 && !mapEdge.Contains(p.Key) && !p.Key.StartsWith("map-edge:", StringComparison.Ordinal))
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new RoadEnd(p.Key, p.Value[0].At, p.Value[0].Piece))
                .ToList();
        }

        private static double Distance(RoadPoint a, RoadPoint b)
        {
            double dx = a.X - b.X, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private sealed class RoadEnd
        {
            public RoadEnd(string endpoint, RoadPoint position, RoadSubmission road) { Endpoint = endpoint; Position = position; Road = road; }
            public string Endpoint { get; }
            public RoadPoint Position { get; }
            public RoadSubmission Road { get; }
            public TurningPlaceSource? Source { get; set; }
        }
    }
}
