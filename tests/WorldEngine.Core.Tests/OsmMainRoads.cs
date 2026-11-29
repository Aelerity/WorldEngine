using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.OSM;

namespace WorldEngine.Core.Tests
{
    internal sealed class OsmNode
    {
        public OsmNode(long id, RoadPoint position) { Id = id; Position = position; }
        public long Id { get; }
        public RoadPoint Position { get; }
    }

    internal sealed class OsmWay
    {
        public OsmWay(long id, long[] nodeIds, RoadPoint[] points, int oneWay, int nodesOnMap, bool insideMap, string name, bool gradeSeparated = false, bool bridge = false)
        {
            Id = id; NodeIds = nodeIds; Points = points; OneWay = oneWay; NodesOnMap = nodesOnMap; InsideMap = insideMap; Name = name; GradeSeparated = gradeSeparated; Bridge = bridge;
        }
        /// <summary>A tunnel (not a building passage), a road on a negative layer or underground: lowered under what it passes beneath (#56).</summary>
        public bool GradeSeparated { get; }
        /// <summary>A bridge or a road on a positive layer: raised over what it crosses (#55).</summary>
        public bool Bridge { get; }
        /// <summary>The street name a player should see: the name tag, else the route number (ref, several joined by " / "); empty when neither.</summary>
        public string Name { get; }
        public long Id { get; }
        public long[] NodeIds { get; }
        public RoadPoint[] Points { get; }
        /// <summary>1 forward, -1 backward, 0 two-way.</summary>
        public int OneWay { get; }
        public int NodesOnMap { get; }
        public bool InsideMap { get; }
        public bool Closed => NodeIds[0] == NodeIds[NodeIds.Length - 1];

        /// <summary>How far along the way (in metres from its first node) the point nearest to p lies.</summary>
        public double PositionAlong(RoadPoint p)
        {
            double best = double.MaxValue, at = 0, travelled = 0;
            for (int i = 1; i < Points.Length; i++)
            {
                RoadPoint a = Points[i - 1], b = Points[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz, l = Math.Sqrt(l2);
                double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
                double ex = a.X + dx * t - p.X, ez = a.Z + dz * t - p.Z, d = ex * ex + ez * ez;
                if (d < best) { best = d; at = travelled + t * l; }
                travelled += l;
            }
            return at;
        }

        public int NearestVertex(RoadPoint p)
        {
            int best = 0; double bestDistance = double.MaxValue;
            for (int i = 0; i < Points.Length; i++)
            {
                double dx = Points[i].X - p.X, dz = Points[i].Z - p.Z, d = dx * dx + dz * dz;
                if (d < bestDistance) { bestDistance = d; best = i; }
            }
            return best;
        }
    }

    /// <summary>
    /// The recorded OpenStreetMap main roads of a test place, read straight from the recorded XML
    /// with no WorldEngine code, as the independent truth for the Roads Layer tests. Bridges and
    /// tunnels join the roads at their ends like any road. (Changed deliberately by #56: tunnels
    /// used to join no junction while they were skipped.)
    /// </summary>
    internal sealed class OsmMainRoads
    {
        // The cache identity the Roads Layer downloads under (RoadsLayer.CacheEpoch).
        private const string CacheEpoch = "worldengine-roads/1";
        private static readonly HashSet<string> Classes = new HashSet<string>(StringComparer.Ordinal)
        {
            "motorway", "trunk", "primary", "secondary", "tertiary",
            "motorway_link", "trunk_link", "primary_link", "secondary_link", "tertiary_link"
        };

        private readonly Dictionary<long, int> _uses;

        private OsmMainRoads(IReadOnlyList<OsmWay> ways, Dictionary<long, int> uses, IReadOnlyList<OsmNode> junctions, int highwayWays)
        {
            Ways = ways; _uses = uses; JunctionNodes = junctions; HighwayWays = highwayWays;
        }

        public IReadOnlyList<OsmWay> Ways { get; }

        /// <summary>Every downloaded way with a highway tag, of any class: the Roads Layer's source total.</summary>
        public int HighwayWays { get; }

        /// <summary>Nodes on the map (away from its edge) where main roads meet.</summary>
        public IReadOnlyList<OsmNode> JunctionNodes { get; }

        /// <summary>Pieces a way inside the map splits into: one more than its interior junctions.</summary>
        public int ExpectedPieces(OsmWay way)
        {
            int interior = 0;
            for (int i = 1; i < way.NodeIds.Length - 1; i++)
                if (_uses[way.NodeIds[i]] >= 2) interior++;
            return interior + 1;
        }

        internal static bool GradeSeparated(IReadOnlyDictionary<string, string> tags)
        {
            bool Yes(string key) => tags.TryGetValue(key, out string? v) && v.Length > 0 && !new[] { "no", "false", "0" }.Contains(v.ToLowerInvariant());
            bool tunnel = Yes("tunnel") && !string.Equals(tags["tunnel"], "building_passage", StringComparison.OrdinalIgnoreCase);
            bool below = !Yes("bridge") && Layer(tags) < 0;
            bool underground = tags.TryGetValue("location", out string? loc) && string.Equals(loc, "underground", StringComparison.OrdinalIgnoreCase);
            return tunnel || below || underground;
        }

        /// <summary>A bridge, or a road on a positive layer, that is not also a tunnel or underground.</summary>
        internal static bool Bridge(IReadOnlyDictionary<string, string> tags) =>
            !GradeSeparated(tags) && ((tags.TryGetValue("bridge", out string? v) && v.Length > 0 && !new[] { "no", "false", "0" }.Contains(v.ToLowerInvariant())) || Layer(tags) > 0);

        private static int Layer(IReadOnlyDictionary<string, string> tags) =>
            tags.TryGetValue("layer", out string? l) && int.TryParse(l, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;

        public static async Task<OsmMainRoads?> ReadAsync(TestPlace place, ISourceData recording)
        {
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            OsmTransportRequestPlan plan = new OpenStreetMapTransportProvider().Plan(context, CacheEpoch);
            var coordinates = new Dictionary<long, Wgs84Coordinate>();
            var raw = new List<(long Id, long[] Nodes, Dictionary<string, string> Tags)>();
            foreach (OsmTransportRequestSlice slice in plan.Slices)
            {
                SourceResponse response = await recording.FetchAsync(slice.Request, CancellationToken.None);
                if (!response.Succeeded) return null;
                using (Stream stream = response.OpenRead())
                using (XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
                {
                    while (reader.Read())
                    {
                        if (reader.NodeType != XmlNodeType.Element) continue;
                        if (reader.Name == "node")
                        {
                            long id = long.Parse(reader.GetAttribute("id")!, CultureInfo.InvariantCulture);
                            coordinates[id] = new Wgs84Coordinate(double.Parse(reader.GetAttribute("lat")!, CultureInfo.InvariantCulture), double.Parse(reader.GetAttribute("lon")!, CultureInfo.InvariantCulture));
                        }
                        else if (reader.Name == "way")
                        {
                            long id = long.Parse(reader.GetAttribute("id")!, CultureInfo.InvariantCulture);
                            var nodes = new List<long>();
                            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                            if (!reader.IsEmptyElement)
                            {
                                int depth = reader.Depth;
                                while (reader.Read() && reader.Depth > depth)
                                {
                                    if (reader.NodeType != XmlNodeType.Element) continue;
                                    if (reader.Name == "nd") nodes.Add(long.Parse(reader.GetAttribute("ref")!, CultureInfo.InvariantCulture));
                                    else if (reader.Name == "tag") tags[reader.GetAttribute("k")!] = reader.GetAttribute("v")!;
                                }
                            }
                            raw.Add((id, nodes.ToArray(), tags));
                        }
                    }
                }
            }

            double half = place.MapSizeMetres / 2;
            RoadPoint Project(long node) { Cs2HorizontalCoordinate p = context.RealToCS2(coordinates[node]); return new RoadPoint(p.X, p.Z); }
            bool OnMap(RoadPoint p, double margin) => Math.Abs(p.X) < half - margin && Math.Abs(p.Z) < half - margin;

            var ways = new List<OsmWay>();
            var uses = new Dictionary<long, int>();
            foreach (var w in raw.GroupBy(w => w.Id).Select(g => g.First()))
            {
                if (!w.Tags.TryGetValue("highway", out string? highway) || !Classes.Contains(highway)) continue;
                if (w.Tags.TryGetValue("area", out string? area) && area == "yes") continue;
                RoadPoint[] points = w.Nodes.Select(Project).ToArray();
                w.Tags.TryGetValue("oneway", out string? oneway);
                w.Tags.TryGetValue("junction", out string? junction);
                int direction = oneway == "-1" ? -1
                    : oneway == "yes" || oneway == "true" || oneway == "1" ? 1
                    : oneway == null && (highway == "motorway" || junction == "roundabout") ? 1 : 0;
                w.Tags.TryGetValue("name", out string? name);
                w.Tags.TryGetValue("ref", out string? reference);
                string streetName = !string.IsNullOrWhiteSpace(name) ? name!.Trim()
                    : string.Join(" / ", (reference ?? string.Empty).Split(';').Select(r => r.Trim()).Where(r => r.Length > 0));
                bool grade = GradeSeparated(w.Tags);
                ways.Add(new OsmWay(w.Id, w.Nodes, points, direction, points.Count(p => OnMap(p, 0)), points.All(p => OnMap(p, 1)), streetName, grade, Bridge(w.Tags)));
                for (int i = 0; i < w.Nodes.Length; i++)
                {
                    if (i == w.Nodes.Length - 1 && w.Nodes[i] == w.Nodes[0]) continue; // closing node of a closed way
                    uses[w.Nodes[i]] = uses.TryGetValue(w.Nodes[i], out int n) ? n + 1 : 1;
                }
            }
            OsmNode[] junctions = uses.Where(u => u.Value >= 2).Select(u => new OsmNode(u.Key, Project(u.Key))).Where(n => OnMap(n.Position, 5)).ToArray();
            return new OsmMainRoads(ways, uses, junctions, raw.Where(w => w.Tags.ContainsKey("highway")).Select(w => w.Id).Distinct().Count());
        }
    }
}
