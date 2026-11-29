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
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The recorded OpenStreetMap railway tracks of a test place with a node on the map, read
    /// straight from the recorded XML with no WorldEngine planning code: the independent truth
    /// for the Rail Layer tests.
    /// </summary>
    internal sealed class Railways
    {
        private const string CacheEpoch = "worldengine-roads/1";

        /// <summary>
        /// Railway values that are tracks (in use or not), as opposed to platforms, stations and the like.
        /// The transport download reads the working kinds (<see cref="Read"/>); a track of another kind is
        /// read only when it is also a road (highway tag), such as a street over a disused siding.
        /// </summary>
        public static readonly HashSet<string> Read = new HashSet<string>(StringComparer.Ordinal) { "rail", "narrow_gauge", "light_rail", "subway", "tram" };

        public static readonly HashSet<string> TrackValues = new HashSet<string>(StringComparer.Ordinal)
        {
            "rail", "narrow_gauge", "preserved", "tram", "light_rail", "subway", "monorail", "funicular", "miniature",
            "abandoned", "disused", "construction", "proposed", "razed", "dismantled", "planned"
        };

        private Railways(IReadOnlyList<Track> tracks, IReadOnlyDictionary<long, RoadPoint> positions, IEnumerable<long> bufferStops, IEnumerable<long> crossings)
        {
            Tracks = tracks; Positions = positions; BufferStops = new HashSet<long>(bufferStops); LevelCrossings = new HashSet<long>(crossings);
        }

        public IReadOnlyList<Track> Tracks { get; }

        /// <summary>Ticket 181: the game position (x, z) of every node of the recorded tracks.</summary>
        public IReadOnlyDictionary<long, RoadPoint> Positions { get; }

        /// <summary>Ticket 181: nodes tagged railway=buffer_stop.</summary>
        public HashSet<long> BufferStops { get; }

        /// <summary>Ticket 181: nodes tagged railway=level_crossing or tram_level_crossing.</summary>
        public HashSet<long> LevelCrossings { get; }

        internal sealed class Track
        {
            public Track(long id, string value, string preferredDirection = "", string oneway = "", IReadOnlyList<long>? nodes = null)
            {
                Id = id; Value = value; PreferredDirection = preferredDirection; Oneway = oneway; Nodes = nodes ?? Array.Empty<long>();
            }
            public long Id { get; }
            /// <summary>The way's nodes in order (ticket 181).</summary>
            public IReadOnlyList<long> Nodes { get; }
            public string Value { get; }
            /// <summary>The railway:preferred_direction tag, empty without one.</summary>
            public string PreferredDirection { get; }
            /// <summary>The oneway tag, empty without one.</summary>
            public string Oneway { get; }
        }

        /// <summary>For the tram and light rail tracks: how many carry railway:preferred_direction (by value) and oneway.</summary>
        public string DirectionCoverage()
        {
            string Of(string value)
            {
                Track[] tracks = Tracks.Where(t => t.Value == value).ToArray();
                return tracks.Length + " " + value + ": " + string.Join(", ", tracks.GroupBy(t => t.PreferredDirection.Length == 0 ? "untagged" : t.PreferredDirection)
                    .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key + " " + g.Count()))
                    + ", oneway " + tracks.Count(t => t.Oneway.Length != 0);
            }
            return "railway:preferred_direction on " + Of("tram") + "; " + Of("light_rail") + "; " + Of("rail");
        }

        public static async Task<Railways?> ReadAsync(TestPlace place, ISourceData recording)
        {
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            OsmTransportRequestPlan plan = new OpenStreetMapTransportProvider().Plan(context, CacheEpoch);
            var coordinates = new Dictionary<long, Wgs84Coordinate>();
            var bufferStops = new List<long>();
            var crossings = new List<long>();
            var ways = new Dictionary<long, (long[] Nodes, string Value, string Preferred, string Oneway)>();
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
                            if (!reader.IsEmptyElement)
                            {
                                int depth = reader.Depth;
                                while (reader.Read() && reader.Depth > depth)
                                    if (reader.NodeType == XmlNodeType.Element && reader.Name == "tag" && reader.GetAttribute("k") == "railway")
                                    {
                                        if (reader.GetAttribute("v") == "buffer_stop") bufferStops.Add(id);
                                        if (reader.GetAttribute("v") == "level_crossing" || reader.GetAttribute("v") == "tram_level_crossing") crossings.Add(id);
                                    }
                            }
                        }
                        else if (reader.Name == "way")
                        {
                            long id = long.Parse(reader.GetAttribute("id")!, CultureInfo.InvariantCulture);
                            var nodes = new List<long>();
                            string railway = string.Empty, preferred = string.Empty, oneway = string.Empty;
                            bool highway = false;
                            if (!reader.IsEmptyElement)
                            {
                                int depth = reader.Depth;
                                while (reader.Read() && reader.Depth > depth)
                                {
                                    if (reader.NodeType != XmlNodeType.Element) continue;
                                    if (reader.Name == "nd") nodes.Add(long.Parse(reader.GetAttribute("ref")!, CultureInfo.InvariantCulture));
                                    else if (reader.Name == "tag" && reader.GetAttribute("k") == "railway") railway = reader.GetAttribute("v")!;
                                    else if (reader.Name == "tag" && reader.GetAttribute("k") == "highway") highway = true;
                                    else if (reader.Name == "tag" && reader.GetAttribute("k") == "railway:preferred_direction") preferred = reader.GetAttribute("v")!;
                                    else if (reader.Name == "tag" && reader.GetAttribute("k") == "oneway") oneway = reader.GetAttribute("v")!;
                                }
                            }
                            if (Read.Contains(railway) || (highway && TrackValues.Contains(railway))) ways[id] = (nodes.ToArray(), railway, preferred, oneway);
                        }
                    }
                }
            }
            double half = place.MapSizeMetres / 2;
            bool OnMap(long node)
            {
                if (!coordinates.TryGetValue(node, out Wgs84Coordinate c)) return false;
                Cs2HorizontalCoordinate p = context.RealToCS2(c);
                return Math.Abs(p.X) < half && Math.Abs(p.Z) < half;
            }
            var onMap = ways.Where(w => w.Value.Nodes.Any(OnMap)).OrderBy(w => w.Key).ToArray();
            var positions = new Dictionary<long, RoadPoint>();
            foreach (long node in onMap.SelectMany(w => w.Value.Nodes))
                if (!positions.ContainsKey(node) && coordinates.TryGetValue(node, out Wgs84Coordinate c))
                {
                    Cs2HorizontalCoordinate p = context.RealToCS2(c);
                    positions[node] = new RoadPoint(p.X, p.Z);
                }
            return new Railways(onMap.Select(w => new Track(w.Key, w.Value.Value, w.Value.Preferred, w.Value.Oneway, w.Value.Nodes)).ToArray(), positions, bufferStops, crossings);
        }
    }
}
