using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Step 1 of the Roads Layer: which OpenStreetMap ways the player's Detail level includes, and
    /// one summary report entry per reason class for the ways it leaves out.
    /// </summary>
    /// <remarks>
    /// Every way with a highway tag gets exactly one <see cref="WayKind"/> from <see cref="Classify"/>,
    /// read off its tags alone, except that a plain service road (no service tag, an alley or another
    /// unlisted service value) is decided by the network in one pass after all ways are classified:
    /// <para>
    /// Plain service roads that share a node form groups. A group whose ways together touch the
    /// network of main roads and streets at two or more distinct nodes is a through connection and
    /// is included from Streets; any other group is a dead end and is included from Everything.
    /// A through group is kept whole, spurs and all. Private streets do not count as streets here.
    /// </para>
    /// </remarks>
    internal sealed class RoadSelection
    {
        /// <summary>What a way is, as far as the Detail level is concerned.</summary>
        internal enum WayKind
        {
            Main,
            Street,
            /// <summary>A plain service road; becomes ThroughService or DeadEndService by the network.</summary>
            PlainService,
            ThroughService,
            DeadEndService,
            MinorService,
            Private,
            OtherDriveable,
            NotInUse,
            Path,
            NotARoad,
            /// <summary>A highway drawn as an area (area=yes); the parser keeps no line for it.</summary>
            Area
        }

        private sealed class KindRow
        {
            public KindRow(DetailLevel? lowest, string summary, string reason)
            {
                Lowest = lowest; Summary = summary; Reason = reason;
            }

            /// <summary>The lowest Detail level that includes the way; null when no level does.</summary>
            public DetailLevel? Lowest { get; }

            /// <summary>The report's summary feature name for ways of this kind that are left out.</summary>
            public string Summary { get; }

            /// <summary>Why they are left out, when no Detail level includes them.</summary>
            public string Reason { get; }
        }

        private static readonly Dictionary<WayKind, KindRow> Kinds = new Dictionary<WayKind, KindRow>
        {
            { WayKind.Main, new KindRow(DetailLevel.MainRoads, "Main roads", string.Empty) },
            { WayKind.Street, new KindRow(DetailLevel.Streets, "Residential, unclassified and living streets", string.Empty) },
            { WayKind.ThroughService, new KindRow(DetailLevel.Streets, "Service roads that connect two streets", string.Empty) },
            { WayKind.DeadEndService, new KindRow(DetailLevel.Everything, "Service roads and alleys that do not connect two streets", string.Empty) },
            { WayKind.MinorService, new KindRow(DetailLevel.Everything, "Driveways, parking aisles and drive-throughs", string.Empty) },
            { WayKind.Private, new KindRow(DetailLevel.Everything, "Private streets and service roads", string.Empty) },
            { WayKind.OtherDriveable, new KindRow(DetailLevel.Everything, "Tracks and roads of unknown class", string.Empty) },
            { WayKind.NotInUse, new KindRow(null, "Roads not open to traffic", "under construction, proposed, abandoned or disused") },
            { WayKind.Path, new KindRow(null, "Paths", "footways, cycleways, paths and steps are not roads; they belong to the paths Layer") },
            { WayKind.NotARoad, new KindRow(null, "Other ways that are not roads for cars", "platforms, busways, raceways and other highway features that are not public roads for cars") },
            { WayKind.Area, new KindRow(null, "Squares and parking areas", "drawn as areas, not as road centre lines") },
        };

        private static readonly HashSet<string> MainClasses = Set("motorway", "trunk", "primary", "secondary", "tertiary",
            "motorway_link", "trunk_link", "primary_link", "secondary_link", "tertiary_link");
        internal static readonly string MainHighways = string.Join("|", MainClasses.OrderBy(h => h, StringComparer.Ordinal));
        private static readonly HashSet<string> StreetClasses = Set("residential", "unclassified", "living_street");
        private static readonly HashSet<string> OtherDriveableClasses = Set("track", "road");
        private static readonly HashSet<string> NotInUseClasses = Set("construction", "proposed", "planned", "abandoned", "disused", "razed", "demolished");
        private static readonly HashSet<string> PathClasses = Set("footway", "path", "cycleway", "pedestrian", "steps", "bridleway", "corridor", "sidewalk", "crossing");
        private static readonly HashSet<string> MinorServiceValues = Set("driveway", "parking_aisle", "drive-through", "emergency_access");
        private static readonly HashSet<string> PrivateValues = Set("private", "no");

        /// <summary>The kind of one way from its tags alone. This is the whole tag table.</summary>
        internal static WayKind Classify(TransportWaySemantics s)
        {
            string highway = s.Highway;
            if (MainClasses.Contains(highway)) return WayKind.Main;
            if (StreetClasses.Contains(highway)) return IsPrivate(s) ? WayKind.Private : WayKind.Street;
            if (highway == "service")
            {
                if (MinorServiceValues.Contains(s.Service)) return WayKind.MinorService;
                return IsPrivate(s) ? WayKind.Private : WayKind.PlainService;
            }
            if (OtherDriveableClasses.Contains(highway)) return WayKind.OtherDriveable;
            if (NotInUseClasses.Contains(highway)) return WayKind.NotInUse;
            if (PathClasses.Contains(highway)) return WayKind.Path;
            return WayKind.NotARoad;
        }

        /// <summary>The road class the road type is chosen by, for a way some Detail level includes.</summary>
        internal static RoadClass RoadClassOf(string highway)
        {
            switch (highway)
            {
                case "motorway": return RoadClass.Motorway;
                case "motorway_link": return RoadClass.MotorwayLink;
                case "trunk":
                case "trunk_link": return RoadClass.Trunk;
                case "primary":
                case "primary_link": return RoadClass.Primary;
                case "secondary":
                case "secondary_link": return RoadClass.Secondary;
                case "tertiary":
                case "tertiary_link": return RoadClass.Tertiary;
                case "residential": return RoadClass.Residential;
                case "living_street": return RoadClass.LivingStreet;
                case "service": return RoadClass.Service;
                case "track": return RoadClass.Track;
                default: return RoadClass.Unclassified;
            }
        }

        private RoadSelection(IReadOnlyList<TransportWay> included, IReadOnlyList<ReportEntry> leftOut)
        {
            Included = included; LeftOut = leftOut;
        }

        /// <summary>The ways the Detail level includes, in source order.</summary>
        public IReadOnlyList<TransportWay> Included { get; }

        /// <summary>One skipped entry per reason class, counting the ways left out.</summary>
        public IReadOnlyList<ReportEntry> LeftOut { get; }

        // The parser's reason for a highway way drawn as an area, which it does not keep as a way.
        private const string HighwayAreaDisposition = "non-linear-highway-area";

        /// <summary>Selects the ways with a highway tag for a Detail level.</summary>
        public static RoadSelection Select(TransportDataset dataset, DetailLevel level) => Select(dataset, level, RoadClasses.All);

        private static readonly HashSet<string> HighwayClasses = Set("motorway", "trunk", "motorway_link", "trunk_link");
        private static readonly HashSet<string> ArterialClasses = Set("primary", "secondary", "primary_link", "secondary_link");

        private static readonly HashSet<string> CollectorClasses = Set("tertiary", "tertiary_link");

        /// <summary>The class a road counts as in the Advanced choice of road classes; everything that is not a main road is Local.</summary>
        internal static RoadClasses ClassOf(string highway) =>
            HighwayClasses.Contains(highway) ? RoadClasses.Highways
            : ArterialClasses.Contains(highway) ? RoadClasses.Arterials
            : CollectorClasses.Contains(highway) ? RoadClasses.Collectors
            : RoadClasses.Local;

        /// <summary>Selects the ways with a highway tag that the Detail level includes and whose class is chosen.</summary>
        public static RoadSelection Select(TransportDataset dataset, DetailLevel level, RoadClasses classes)
        {
            TransportWay[] roads = dataset.Ways.Where(w => w.Semantics.Highway.Length != 0).ToArray();
            WayKind[] kinds = roads.Select(w => Classify(w.Semantics)).ToArray();
            ResolvePlainService(roads, kinds);

            var included = new List<TransportWay>();
            var leftOut = new Dictionary<WayKind, int>();
            var tunnels = new List<ReportEntry>();
            int byClass = 0;
            for (int i = 0; i < roads.Length; i++)
            {
                DetailLevel? lowest = Kinds[kinds[i]].Lowest;
                if (lowest.HasValue && lowest.Value <= level)
                {
                    if ((classes & ClassOf(roads[i].Semantics.Highway)) != 0) included.Add(roads[i]);
                    else byClass++;
                }
                else if (lowest.HasValue && Tunnels.IsMapped(roads[i]))
                    tunnels.Add(new ReportEntry(Outcome.Skipped, RoadsLayer.FeatureName(roads[i]),
                        "the tunnel was left out at Detail level " + DisplayName(level) + ". It is included from " + DisplayName(lowest.Value)));
                else leftOut[kinds[i]] = leftOut.TryGetValue(kinds[i], out int n) ? n + 1 : 1;
            }
            int areas = dataset.Dispositions
                .Where(d => d.ElementType == TransportSourceElementType.Way && d.Reason == HighwayAreaDisposition)
                .Select(d => d.SourceId).Distinct().Count();
            if (areas > 0) leftOut[WayKind.Area] = areas;

            ReportEntry[] entries = leftOut.OrderBy(k => k.Key).Select(k =>
            {
                KindRow row = Kinds[k.Key];
                string count = k.Value.ToString(CultureInfo.InvariantCulture) + (k.Value == 1 ? " way" : " ways");
                string reason = row.Lowest.HasValue
                    ? count + " not included at Detail level " + DisplayName(level) + "; included from " + DisplayName(row.Lowest.Value)
                    : count + ": " + row.Reason;
                return new ReportEntry(Outcome.Skipped, row.Summary, reason, k.Value);
            }).Concat(tunnels).ToArray();
            if (byClass > 0)
                entries = entries.Concat(new[] { new ReportEntry(Outcome.Skipped, "Roads of other classes",
                    byClass.ToString(CultureInfo.InvariantCulture) + (byClass == 1 ? " way" : " ways") + " not included: the Advanced option \"" + Panel.PanelTexts.RoadClassesGroup
                    + "\" is set to " + RoadClassChoice.Text(classes), byClass) }).ToArray();
            return new RoadSelection(included, entries);
        }

        public static string DisplayName(DetailLevel level)
        {
            switch (level)
            {
                case DetailLevel.MainRoads: return "Main roads";
                case DetailLevel.Streets: return "Streets";
                default: return "Everything";
            }
        }

        // The one network pass: groups of plain service roads become through or dead-end service.
        private static void ResolvePlainService(TransportWay[] roads, WayKind[] kinds)
        {
            var streetNodes = new HashSet<long>();
            for (int i = 0; i < roads.Length; i++)
                if (kinds[i] == WayKind.Main || kinds[i] == WayKind.Street) streetNodes.UnionWith(roads[i].OrderedNodeIds);

            int[] parent = Enumerable.Range(0, roads.Length).ToArray();
            int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            var firstAtNode = new Dictionary<long, int>();
            for (int i = 0; i < roads.Length; i++)
            {
                if (kinds[i] != WayKind.PlainService) continue;
                foreach (long node in roads[i].OrderedNodeIds)
                {
                    if (firstAtNode.TryGetValue(node, out int other)) parent[Find(i)] = Find(other);
                    else firstAtNode[node] = i;
                }
            }

            var touches = new Dictionary<int, HashSet<long>>();
            for (int i = 0; i < roads.Length; i++)
            {
                if (kinds[i] != WayKind.PlainService) continue;
                int root = Find(i);
                if (!touches.TryGetValue(root, out HashSet<long>? nodes)) touches[root] = nodes = new HashSet<long>();
                foreach (long node in roads[i].OrderedNodeIds)
                    if (streetNodes.Contains(node)) nodes.Add(node);
            }
            for (int i = 0; i < roads.Length; i++)
                if (kinds[i] == WayKind.PlainService)
                    kinds[i] = touches[Find(i)].Count >= 2 ? WayKind.ThroughService : WayKind.DeadEndService;
        }

        private static bool IsPrivate(TransportWaySemantics s) =>
            PrivateValues.Contains(s.Access) || PrivateValues.Contains(s.MotorVehicle) || PrivateValues.Contains(s.Vehicle);

        private static HashSet<string> Set(params string[] values) => new HashSet<string>(values, StringComparer.Ordinal);
    }
}
