using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Roads
{
    /// <summary>
    /// Roads from the OpenMapTiles <c>transportation</c> and <c>transportation_name</c> layers of the
    /// OpenFreeMap vector tiles the water Layer already downloads: the second road source, used when
    /// the OpenStreetMap road servers (Overpass) do not answer. Produces the same
    /// <see cref="TransportDataset"/> the Overpass download does, so selection, lane defaults,
    /// clean-up, bridges and tunnels and names run unchanged.
    /// </summary>
    /// <remarks>
    /// Tiles carry no node ids, cut ways at tile borders, merge touching ways of equal attributes
    /// within a tile and keep names in a separate layer. So:
    /// <list type="number">
    /// <item>Pieces are cut at their tile's edge (tiles overlap by a buffer) and pieces of equal
    /// attributes whose cut ends meet across a border (within <see cref="BorderJoinMetres"/>) are
    /// stitched into one line.</item>
    /// <item>Junctions are built geometrically: ends within <see cref="EndSnapMetres"/> of each
    /// other always join (a bridge's end meets the road it continues); an end on another line,
    /// two lines crossing, and a vertex touching another line within <see cref="TouchMetres"/>
    /// join only between lines on the same level (same bridge/tunnel kind and layer), so a road
    /// never gets a junction with a bridge over it or a tunnel under it.</item>
    /// <item>Lines are split at every junction, each stretch takes the name of the
    /// <c>transportation_name</c> line it runs along, and stretches of equal attributes and name
    /// are joined again into ways running straight on through junctions.</item>
    /// </list>
    /// Classes map to OpenStreetMap highway values in <see cref="HighwayOf"/>. Tiles carry no lane
    /// counts, no roundabout flag (rings are found by their shape, <see cref="MarkRings"/>) and only a
    /// bridge/tunnel kind and layer.
    /// </remarks>
    internal sealed class VectorTileRoads
    {
        /// <summary>Tag on every way read from tiles; the Roads Layer names such roads "tiles:road:N".</summary>
        public const string SourceTag = "worldengine:source";
        public const string SourceValue = "map-tiles";

        /// <summary>Cut ends of two pieces in neighbouring tiles closer than this are one line.</summary>
        public const double BorderJoinMetres = 0.5;

        /// <summary>A line's end this close to another line's end, or (same level) to another line, is a junction.</summary>
        public const double EndSnapMetres = 2.0;

        /// <summary>A vertex this close to another line on the same level is a junction (tiles simplify a shared vertex away from one of two lines).</summary>
        public const double TouchMetres = 0.6;

        /// <summary>How far from a stretch a name line may run and still name it.</summary>
        public const double NameSearchMetres = 4.0;

        /// <summary>Junction marks closer than this along one line are one junction.</summary>
        private const double MarkMergeMetres = 1.0;

        private const double GridCell = 25d;
        private const string HighwayAreaDisposition = "non-linear-highway-area";

        private readonly int _zoom;
        private readonly double _metresPerTile;
        private readonly bool _rail;
        private readonly List<Line> _pieces = new List<Line>();
        private readonly List<NameLine> _names = new List<NameLine>();
        private readonly HashSet<ulong> _areaIds = new HashSet<ulong>();
        private int _areasWithoutId;
        private int _tile;

        /// <param name="zoom">The zoom of the tiles added.</param>
        /// <param name="latitude">A latitude in the area (the map centre): sets the metres per tile unit.</param>
        /// <param name="rail">Read the railways (<c>rail</c> and <c>transit</c> classes, as <c>railway</c> ways) instead of the highways (ticket #86).</param>
        public VectorTileRoads(int zoom, double latitude, bool rail = false)
        {
            if (zoom < 0 || zoom > 22) throw new ArgumentOutOfRangeException(nameof(zoom));
            _zoom = zoom;
            _rail = rail;
            _metresPerTile = 40075016.686 * Math.Cos(latitude * Math.PI / 180d) / (1 << zoom);
        }

        /// <summary>
        /// OpenMapTiles class (and subclass, ramp) to the OpenStreetMap highway value the Detail
        /// levels and the lane table read; null for features that are not highways (rail, ferries,
        /// piers, bridges drawn as areas). This is the whole class table.
        /// </summary>
        internal static string? HighwayOf(string? omtClass, string? subclass, bool ramp)
        {
            switch (omtClass)
            {
                case "motorway":
                case "trunk":
                case "primary":
                case "secondary":
                case "tertiary":
                    return ramp ? omtClass + "_link" : omtClass;
                // residential, unclassified, living_street and road: the lane table treats them alike.
                case "minor": return "residential";
                case "service": return "service";
                case "track": return "track";
                case "path": return string.IsNullOrEmpty(subclass) ? "path" : subclass;
                case "raceway": return "raceway";
                case "busway": return "busway";
                case "bus_guideway": return "bus_guideway";
                default:
                    if (omtClass != null && omtClass.EndsWith("_construction", StringComparison.Ordinal)) return "construction";
                    return null;
            }
        }

        /// <summary>
        /// OpenMapTiles class and subclass to the OpenStreetMap railway value: <c>rail</c> (subclasses
        /// rail, narrow_gauge, preserved, funicular) and <c>transit</c> (light_rail, subway, tram,
        /// monorail); null for every other class.
        /// </summary>
        internal static string? RailwayOf(string? omtClass, string? subclass)
        {
            if (omtClass != "rail" && omtClass != "transit") return null;
            return string.IsNullOrEmpty(subclass) ? omtClass : subclass;
        }

        /// <summary>Path tags tiles carry that the Paths Layer reads: who may use a path and whether it is indoors.</summary>
        private static readonly string[] PathKeys = { "foot", "bicycle", "horse", "indoor" };

        /// <summary>Adds one tile, given as its (possibly gzip-compressed) bytes; an empty tile has no roads.</summary>
        public void AddTile(int x, int y, byte[] bytes)
        {
            _tile++;
            if (bytes == null || bytes.Length == 0) return;
            byte[] b = VectorTileWater.Unzip(bytes);
            int i = 0;
            while (i < b.Length)
            {
                ulong key = VectorTileWater.Varint(b, ref i);
                if ((key & 7) != 2) { VectorTileWater.Skip(b, ref i, (int)(key & 7)); continue; }
                int length = checked((int)VectorTileWater.Varint(b, ref i));
                if (key >> 3 == 3) ReadLayer(b, i, i + length, x, y);
                i += length;
            }
        }

        // ---- Decoding ---------------------------------------------------------------------------

        private void ReadLayer(byte[] b, int start, int end, int tx, int ty)
        {
            string? name = null;
            uint extent = 4096;
            var keys = new List<string>();
            var values = new List<string>();
            var features = new List<KeyValuePair<int, int>>();
            int i = start;
            while (i < end)
            {
                ulong key = VectorTileWater.Varint(b, ref i);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (field == 5 && wire == 0) { extent = (uint)VectorTileWater.Varint(b, ref i); continue; }
                if (wire != 2) { VectorTileWater.Skip(b, ref i, wire); continue; }
                int length = checked((int)VectorTileWater.Varint(b, ref i));
                if (field == 1) name = Encoding.UTF8.GetString(b, i, length);
                else if (field == 2) features.Add(new KeyValuePair<int, int>(i, i + length));
                else if (field == 3) keys.Add(Encoding.UTF8.GetString(b, i, length));
                else if (field == 4) values.Add(VectorTileWater.ReadValue(b, i, i + length));
                i += length;
            }
            bool roads = name == "transportation", names = name == "transportation_name";
            if (!roads && !names) return;
            foreach (KeyValuePair<int, int> feature in features)
            {
                Feature f = ReadFeature(b, feature.Key, feature.Value, keys, values);
                if (roads) AddRoad(f, extent, tx, ty);
                else AddName(f, extent, tx, ty);
            }
        }

        private sealed class Feature
        {
            public ulong? Id;
            public int GeometryType;
            public readonly Dictionary<string, string> Tags = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly List<uint> Commands = new List<uint>();
            public string? Tag(string key) => Tags.TryGetValue(key, out string? v) ? v : null;
        }

        private static Feature ReadFeature(byte[] b, int start, int end, List<string> keys, List<string> values)
        {
            var f = new Feature();
            int i = start;
            while (i < end)
            {
                ulong key = VectorTileWater.Varint(b, ref i);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (field == 1 && wire == 0) { f.Id = VectorTileWater.Varint(b, ref i); continue; }
                if (field == 3 && wire == 0) { f.GeometryType = (int)VectorTileWater.Varint(b, ref i); continue; }
                if (wire != 2) { VectorTileWater.Skip(b, ref i, wire); continue; }
                int length = checked((int)VectorTileWater.Varint(b, ref i)), stop = i + length;
                if (field == 2)
                {
                    while (i < stop)
                    {
                        int k = (int)VectorTileWater.Varint(b, ref i), v = (int)VectorTileWater.Varint(b, ref i);
                        if (k < keys.Count && v < values.Count) f.Tags[keys[k]] = values[v];
                    }
                }
                else if (field == 4)
                {
                    while (i < stop) f.Commands.Add((uint)VectorTileWater.Varint(b, ref i));
                }
                i = stop;
            }
            return f;
        }

        private void AddRoad(Feature f, uint extent, int tx, int ty)
        {
            string? omtClass = f.Tag("class");
            string? highway = _rail ? RailwayOf(omtClass, f.Tag("subclass")) : HighwayOf(omtClass, f.Tag("subclass"), f.Tag("ramp") == "1" || f.Tag("ramp") == "true");
            if (highway == null) return;
            if (f.GeometryType == 3)
            {
                // A highway drawn as an area (a square, a pedestrian zone): counted once, like the
                // OpenStreetMap parser's areas, not built.
                if (f.Id.HasValue) _areaIds.Add(f.Id.Value); else _areasWithoutId++;
                return;
            }
            if (f.GeometryType != 2) return;

            string brunnel = f.Tag("brunnel") ?? string.Empty;
            int? layer = int.TryParse(f.Tag("layer"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int l) ? l : (int?)null;
            string oneway = f.Tag("oneway") ?? string.Empty;
            bool reverse = oneway == "-1";
            // Paths keep who may use them (paths only: the road classes join exactly as before).
            string extra = omtClass == "path"
                ? string.Join("\n", PathKeys.Where(k => !string.IsNullOrEmpty(f.Tag(k))).Select(k => k + "=" + NormaliseFlag(f.Tag(k)!)))
                : string.Empty;
            var attr = new Attr(omtClass!, highway, oneway == "1" || reverse || oneway == "true",
                brunnel, layer, f.Tag("service") ?? string.Empty, f.Tag("access") ?? string.Empty, f.Tag("surface") ?? string.Empty, _rail, extra);
            foreach (List<KeyValuePair<int, int>> path in VectorTileWater.Paths(f.Commands))
            {
                if (reverse) path.Reverse();
                Clip(path, extent, tx, ty, attr);
            }
        }

        // Tiles write some yes/no tags as 1/0 or true/false.
        private static string NormaliseFlag(string value) => value == "1" || value == "true" ? "yes" : value == "0" || value == "false" ? "no" : value;

        private void AddName(Feature f, uint extent, int tx, int ty)
        {
            if (f.GeometryType != 2) return;
            string name = f.Tag("name") ?? string.Empty, reference = f.Tag("ref") ?? string.Empty;
            if (name.Length == 0 && reference.Length == 0) return;
            foreach (List<KeyValuePair<int, int>> path in VectorTileWater.Paths(f.Commands))
            {
                if (path.Count < 2) continue;
                _names.Add(new NameLine(f.Tag("class") ?? string.Empty, name, reference,
                    path.Select(p => ToMetres(tx + p.Key / (double)extent, ty + p.Value / (double)extent)).ToList()));
            }
        }

        /// <summary>Cuts a path at its tile's edge; a piece end on the edge is marked cut, to be stitched to its neighbour.</summary>
        private void Clip(List<KeyValuePair<int, int>> path, uint extent, int tx, int ty, Attr attr)
        {
            Line? current = null;
            for (int i = 0; i + 1 < path.Count; i++)
            {
                double x0 = path[i].Key, y0 = path[i].Value, x1 = path[i + 1].Key, y1 = path[i + 1].Value;
                double t0 = 0, t1 = 1, dx = x1 - x0, dy = y1 - y0;
                bool inside = ClipEdge(-dx, x0, ref t0, ref t1) && ClipEdge(dx, extent - x0, ref t0, ref t1)
                    && ClipEdge(-dy, y0, ref t0, ref t1) && ClipEdge(dy, extent - y0, ref t0, ref t1);
                if (!inside || t1 <= t0)
                {
                    if (current != null) current.CutEnd = OnEdge(x0, y0, extent);
                    Finish(current);
                    current = null;
                    continue;
                }
                double ax = x0 + dx * t0, ay = y0 + dy * t0, bx = x0 + dx * t1, by = y0 + dy * t1;
                if (current == null)
                {
                    current = new Line(attr, _tile) { CutStart = OnEdge(ax, ay, extent) };
                    current.Points.Add(ToMetres(tx + ax / extent, ty + ay / extent));
                }
                current.Points.Add(ToMetres(tx + bx / extent, ty + by / extent));
                if (t1 < 1)
                {
                    current.CutEnd = true;
                    Finish(current);
                    current = null;
                }
            }
            if (current != null) current.CutEnd = OnEdge(path[path.Count - 1].Key, path[path.Count - 1].Value, extent);
            Finish(current);
        }

        private void Finish(Line? line)
        {
            if (line == null) return;
            // Drop repeated points.
            var points = new List<P>(line.Points.Count);
            foreach (P p in line.Points) if (points.Count == 0 || Distance(points[points.Count - 1], p) > 1e-6) points.Add(p);
            if (points.Count < 2) return;
            line.Points.Clear();
            line.Points.AddRange(points);
            _pieces.Add(line);
        }

        private static bool OnEdge(double x, double y, uint extent) => x <= 0 || y <= 0 || x >= extent || y >= extent;

        private static bool ClipEdge(double p, double q, ref double t0, ref double t1)
        {
            if (p == 0) return q >= 0;
            double r = q / p;
            if (p < 0)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        private P ToMetres(double tileX, double tileY) => new P(tileX * _metresPerTile, tileY * _metresPerTile);

        private Wgs84Coordinate ToWgs84(P p)
        {
            double latitude = Math.Max(-89.999, Math.Min(89.999, VectorTileWater.TileLatitude(p.Y / _metresPerTile, _zoom)));
            double longitude = VectorTileWater.TileLongitude(p.X / _metresPerTile, _zoom);
            while (longitude < -180d) longitude += 360d;
            while (longitude > 180d) longitude -= 360d;
            return new Wgs84Coordinate(latitude, longitude);
        }

        // ---- The road network -------------------------------------------------------------------

        /// <summary>The roads as OpenStreetMap-like ways and nodes, with ids of their own (not OpenStreetMap ids).</summary>
        public TransportDataset ToDataset()
        {
            List<Line> lines = Stitch(_pieces);
            List<Segment> segments = SplitAtJunctions(lines, out Dictionary<long, P> nodes);
            // Tiles can carry one track twice (SF: light rail drawn as two features); one is kept.
            if (_rail) segments = WithoutRepeats(segments);
            Name(segments);
            if (!_rail) MarkRings(segments, nodes);
            List<Segment> ways = JoinIntoWays(segments);

            var transportNodes = new List<TransportNode>();
            var used = new HashSet<long>(ways.SelectMany(w => w.Nodes));
            foreach (long id in used.OrderBy(x => x)) transportNodes.Add(new TransportNode(id, ToWgs84(nodes[id])));
            var transportWays = new List<TransportWay>(ways.Count);
            long wayId = 0;
            foreach (Segment way in ways) transportWays.Add(new TransportWay(++wayId, way.Nodes, way.Tags()));
            var dispositions = transportNodes.Select(n => new TransportSourceDisposition(TransportSourceElementType.Node, n.OsmNodeId, TransportSourceDispositionKind.Represented, "map-tile-road-node"))
                .Concat(transportWays.Select(w => new TransportSourceDisposition(TransportSourceElementType.Way, w.OsmWayId, TransportSourceDispositionKind.Represented, "map-tile-road")))
                .ToList();
            int areas = _areaIds.Count + _areasWithoutId;
            for (int k = 0; k < areas; k++)
                dispositions.Add(new TransportSourceDisposition(TransportSourceElementType.Way, wayId + 1 + k, TransportSourceDispositionKind.SkippedByPolicy, _rail ? "non-linear-railway-area" : HighwayAreaDisposition));
            return new TransportDataset(transportNodes, transportWays, Array.Empty<TransportRelation>(), dispositions);
        }

        /// <summary>Joins pieces of equal attributes whose cut ends meet across a tile border.</summary>
        private static List<Line> Stitch(List<Line> pieces)
        {
            var ends = new SpatialHash<(int Line, bool End)>(1d);
            for (int i = 0; i < pieces.Count; i++)
            {
                if (pieces[i].CutStart) ends.Add(pieces[i].Points[0], (i, false));
                if (pieces[i].CutEnd) ends.Add(pieces[i].Points[pieces[i].Points.Count - 1], (i, true));
            }
            var candidates = new List<(double D, (int, bool) A, (int, bool) B)>();
            foreach ((P p, (int Line, bool End) a) in ends.All())
                foreach ((P q, (int Line, bool End) c) in ends.NearPoints(p, BorderJoinMetres))
                {
                    if (c.Line <= a.Line) continue;
                    Line la = pieces[a.Line], lc = pieces[c.Line];
                    if (la.Tile == lc.Tile || !la.Attr.Equals(lc.Attr)) continue;
                    // A one-way line runs on: one piece's end meets the other's start.
                    if (la.Attr.OneWay && a.End == c.End) continue;
                    double d = Distance(p, q);
                    if (d <= BorderJoinMetres) candidates.Add((d, a, c));
                }
            var links = new Dictionary<(int, bool), (int, bool)>();
            foreach (var c in candidates.OrderBy(c => c.D).ThenBy(c => c.A).ThenBy(c => c.B))
            {
                if (links.ContainsKey(c.A) || links.ContainsKey(c.B)) continue;
                links[c.A] = c.B;
                links[c.B] = c.A;
            }
            var result = new List<Line>();
            foreach (List<(int Item, bool Reversed)> chain in Chains(pieces.Count, links))
            {
                Line first = pieces[chain[0].Item];
                var line = new Line(first.Attr, first.Tile);
                foreach ((int item, bool reversed) in chain)
                {
                    IEnumerable<P> points = reversed ? Enumerable.Reverse(pieces[item].Points) : pieces[item].Points;
                    foreach (P p in points)
                        if (line.Points.Count == 0 || Distance(line.Points[line.Points.Count - 1], p) > BorderJoinMetres) line.Points.Add(p);
                }
                if (line.Points.Count >= 2) result.Add(line);
            }
            return result;
        }

        /// <summary>
        /// Chains of items with two ends each, linked end to end (each end at most one link). Item
        /// ends are (item, false) for the start and (item, true) for the end. A closed ring is
        /// opened at its lowest item.
        /// </summary>
        private static List<List<(int Item, bool Reversed)>> Chains(int count, Dictionary<(int, bool), (int, bool)> links)
        {
            var seen = new bool[count];
            var chains = new List<List<(int, bool)>>();
            void Walk(int start, bool startReversed)
            {
                var chain = new List<(int, bool)>();
                int item = start;
                bool reversed = startReversed;
                while (!seen[item])
                {
                    seen[item] = true;
                    chain.Add((item, reversed));
                    // Leave the item by its far end: its end when forward, its start when reversed.
                    if (!links.TryGetValue((item, !reversed), out (int Item, bool End) next)) break;
                    item = next.Item;
                    // Entered at its end: run it backwards.
                    reversed = next.End;
                }
                chains.Add(chain);
            }
            // Open chains first, from an end with no link.
            for (int i = 0; i < count; i++)
            {
                if (seen[i]) continue;
                if (!links.ContainsKey((i, false))) Walk(i, false);
                else if (!links.ContainsKey((i, true))) Walk(i, true);
            }
            for (int i = 0; i < count; i++) if (!seen[i]) Walk(i, false);
            return chains;
        }

        /// <summary>One way from tiles between two junctions (or a junction and an end), with its node ids.</summary>
        private sealed class Segment
        {
            public Segment(Attr attr, List<long> nodes, List<P> points) { Attr = attr; Nodes = nodes; Points = points; }
            public Attr Attr { get; set; }
            public List<long> Nodes { get; }
            public List<P> Points { get; }
            /// <summary>Part of a ring the shape of a roundabout (<see cref="MarkRings"/>): tagged junction=roundabout.</summary>
            public bool Ring { get; set; }
            public string Name { get; set; } = string.Empty;
            public string Reference { get; set; } = string.Empty;
            /// <summary>Every name sample agreed (a name line runs all along it, not only past part of it).</summary>
            public bool NamedAllAlong { get; set; }
            public long First => Nodes[0];
            public long Last => Nodes[Nodes.Count - 1];

            public IEnumerable<TransportTag> Tags()
            {
                yield return new TransportTag(SourceTag, SourceValue);
                yield return new TransportTag(Attr.Railway ? "railway" : "highway", Attr.Highway);
                if (Attr.OneWay) yield return new TransportTag("oneway", "yes");
                if (Ring) yield return new TransportTag("junction", "roundabout");
                if (Attr.Brunnel == "bridge") yield return new TransportTag("bridge", "yes");
                else if (Attr.Brunnel == "tunnel") yield return new TransportTag("tunnel", "yes");
                else if (Attr.Brunnel == "ford") yield return new TransportTag("ford", "yes");
                if (Attr.Layer.HasValue) yield return new TransportTag("layer", Attr.Layer.Value.ToString(CultureInfo.InvariantCulture));
                if (Attr.Service.Length != 0) yield return new TransportTag("service", Attr.Service);
                if (Attr.Access.Length != 0) yield return new TransportTag("access", Attr.Access);
                if (Attr.Surface.Length != 0) yield return new TransportTag("surface", Attr.Surface);
                if (Attr.Extra.Length != 0)
                    foreach (string kv in Attr.Extra.Split('\n'))
                    {
                        int eq = kv.IndexOf('=');
                        yield return new TransportTag(kv.Substring(0, eq), kv.Substring(eq + 1));
                    }
                if (Name.Length != 0) yield return new TransportTag("name", Name);
                if (Reference.Length != 0) yield return new TransportTag("ref", Reference);
            }
        }

        /// <summary>
        /// Builds the junctions (see the class remarks) and splits every line at them. Returns the
        /// stretches between junctions; <paramref name="nodes"/> gets every node's position.
        /// </summary>
        private static List<Segment> SplitAtJunctions(List<Line> lines, out Dictionary<long, P> nodes)
        {
            // Insertion points on lines: a parameter s (segment index + fraction) and a point id.
            var marks = new List<List<(double S, int Point)>>(lines.Count);
            for (int i = 0; i < lines.Count; i++) marks.Add(new List<(double, int)>());
            var positions = new List<P>();
            var parent = new List<int>();
            int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b); }
            int Mark(int line, double s)
            {
                foreach ((double S, int Point) m in marks[line]) if (Math.Abs(m.S - s) < 1e-9) return m.Point;
                int id = positions.Count;
                positions.Add(At(lines[line], s));
                parent.Add(id);
                marks[line].Add((s, id));
                return id;
            }

            var segmentsIndex = new SpatialHash<(int Line, int Segment)>(GridCell);
            var cumulative = new List<double[]>(lines.Count);
            for (int i = 0; i < lines.Count; i++)
            {
                List<P> pts = lines[i].Points;
                var c = new double[pts.Count];
                for (int k = 1; k < pts.Count; k++) c[k] = c[k - 1] + Distance(pts[k - 1], pts[k]);
                cumulative.Add(c);
                for (int k = 0; k + 1 < pts.Count; k++) segmentsIndex.AddSegment(pts[k], pts[k + 1], (i, k));
            }
            double Along(int line, double s)
            {
                int k = Math.Min((int)Math.Floor(s), lines[line].Points.Count - 2);
                return cumulative[line][k] + (s - k) * (cumulative[line][k + 1] - cumulative[line][k]);
            }

            // Every line end is a mark: a dead end, or a junction once it joins something.
            var endIndex = new SpatialHash<(int Line, bool End)>(EndSnapMetres);
            for (int i = 0; i < lines.Count; i++)
            {
                Mark(i, 0);
                Mark(i, lines[i].Points.Count - 1);
                endIndex.Add(lines[i].Points[0], (i, false));
                endIndex.Add(lines[i].Points[lines[i].Points.Count - 1], (i, true));
            }

            // (a) Ends near ends join on any level (where a bridge meets the road it continues).
            foreach ((P p, (int Line, bool End) a) in endIndex.All())
                foreach ((P q, (int Line, bool End) b) in endIndex.NearPoints(p, EndSnapMetres))
                {
                    if (b.Line < a.Line || (b.Line == a.Line && (!b.End || a.End))) continue;
                    // A line's two ends join only when it is a ring, not when it is shorter than the snap.
                    if (b.Line == a.Line && cumulative[a.Line][lines[a.Line].Points.Count - 1] < 3 * EndSnapMetres) continue;
                    if (Distance(p, q) > EndSnapMetres) continue;
                    Union(Mark(a.Line, a.End ? lines[a.Line].Points.Count - 1 : 0), Mark(b.Line, b.End ? lines[b.Line].Points.Count - 1 : 0));
                }

            // (b) An end on another line and (c) a vertex touching another line: same level only.
            // Where the nearest point is next to the other line's end, (a) or the other line's own
            // (b) decides instead.
            for (int i = 0; i < lines.Count; i++)
            {
                List<P> pts = lines[i].Points;
                for (int v = 0; v < pts.Count; v++)
                {
                    bool end = v == 0 || v == pts.Count - 1;
                    double tolerance = end ? EndSnapMetres : TouchMetres;
                    var nearest = new Dictionary<int, (double D, double S)>();
                    foreach ((int Line, int Segment) seg in segmentsIndex.Near(pts[v], tolerance))
                    {
                        Line other = lines[seg.Line];
                        if (!other.Attr.SameLevel(lines[i].Attr)) continue;
                        (double d, double t) = Project(pts[v], other.Points[seg.Segment], other.Points[seg.Segment + 1]);
                        if (d > tolerance) continue;
                        double s = seg.Segment + t;
                        if (seg.Line == i && Math.Abs(Along(i, s) - Along(i, v)) < 3 * EndSnapMetres) continue;
                        double along = Along(seg.Line, s), length = cumulative[seg.Line][other.Points.Count - 1];
                        if (along <= EndSnapMetres || along >= length - EndSnapMetres) continue;
                        if (!nearest.TryGetValue(seg.Line, out (double D, double S) best) || d < best.D) nearest[seg.Line] = (d, s);
                    }
                    foreach (KeyValuePair<int, (double D, double S)> hit in nearest.OrderBy(h => h.Key))
                        Union(Mark(i, v), Mark(hit.Key, hit.Value.S));
                }
            }

            // (d) Lines crossing on the same level.
            foreach (((int Line, int Segment) a, (int Line, int Segment) b) in segmentsIndex.Pairs())
            {
                if (a.Line == b.Line && Math.Abs(a.Segment - b.Segment) <= 1) continue;
                Line la = lines[a.Line], lb = lines[b.Line];
                if (!la.Attr.SameLevel(lb.Attr)) continue;
                if (!Intersect(la.Points[a.Segment], la.Points[a.Segment + 1], lb.Points[b.Segment], lb.Points[b.Segment + 1], out double t, out double u)) continue;
                Union(Mark(a.Line, a.Segment + t), Mark(b.Line, b.Segment + u));
            }

            // Marks within a metre of each other along one line are one junction (an end that
            // overshoots the road it meets both touches and crosses it).
            for (int i = 0; i < lines.Count; i++)
            {
                var ordered = marks[i].OrderBy(m => m.S).ToList();
                for (int k = 1; k < ordered.Count; k++)
                    if (Along(i, ordered[k].S) - Along(i, ordered[k - 1].S) < MarkMergeMetres) Union(ordered[k - 1].Point, ordered[k].Point);
            }

            // One node per group of joined marks, at their mean position.
            var sum = new Dictionary<int, (double X, double Y, int N)>();
            for (int k = 0; k < positions.Count; k++)
            {
                int root = Find(k);
                sum.TryGetValue(root, out (double X, double Y, int N) s);
                sum[root] = (s.X + positions[k].X, s.Y + positions[k].Y, s.N + 1);
            }
            nodes = new Dictionary<long, P>();
            var nodeOfRoot = new Dictionary<int, long>();
            long nextNode = 0;
            foreach (int root in sum.Keys.OrderBy(r => r))
            {
                nodeOfRoot[root] = ++nextNode;
                (double X, double Y, int N) s = sum[root];
                nodes[nextNode] = new P(s.X / s.N, s.Y / s.N);
            }

            // Split each line at its marks; plain vertices get nodes of their own.
            var segments = new List<Segment>();
            for (int i = 0; i < lines.Count; i++)
            {
                List<P> pts = lines[i].Points;
                var cuts = marks[i].OrderBy(m => m.S).Select(m => (m.S, Node: nodeOfRoot[Find(m.Point)])).ToList();
                var vertices = new List<(double S, long Node, P At, bool Junction)>();
                foreach ((double S, long Node) m in cuts) vertices.Add((m.S, m.Node, nodes[m.Node], true));
                for (int v = 1, c = 0; v + 1 < pts.Count; v++)
                {
                    while (c < cuts.Count && cuts[c].S < v) c++;
                    if (c < cuts.Count && Math.Abs(cuts[c].S - v) < 1e-9) continue;
                    // A vertex between two marks of one junction lies inside the junction.
                    if (c > 0 && c < cuts.Count && cuts[c - 1].Node == cuts[c].Node) continue;
                    nodes[++nextNode] = pts[v];
                    vertices.Add((v, nextNode, pts[v], false));
                }
                vertices.Sort((x, y) => x.S.CompareTo(y.S));

                List<long>? ids = null;
                List<P>? points = null;
                foreach ((double S, long Node, P At, bool Junction) vertex in vertices)
                {
                    if (ids == null) { ids = new List<long> { vertex.Node }; points = new List<P> { vertex.At }; continue; }
                    long previous = ids[ids.Count - 1];
                    if (vertex.Node == previous || (!vertex.Junction && Distance(points![points.Count - 1], vertex.At) < 0.05)) continue;
                    ids.Add(vertex.Node);
                    points!.Add(vertex.At);
                    if (vertex.Junction)
                    {
                        if (ids.Count >= 2) segments.Add(new Segment(lines[i].Attr, ids, points));
                        ids = new List<long> { vertex.Node };
                        points = new List<P> { vertex.At };
                    }
                }
            }
            return segments;
        }

        /// <summary>Stretches between the same two nodes whose middles lie within a metre of each other: the first is kept.</summary>
        private static List<Segment> WithoutRepeats(List<Segment> segments)
        {
            var seen = new Dictionary<(long, long), List<P>>();
            var result = new List<Segment>(segments.Count);
            foreach (Segment s in segments)
            {
                var key = (Math.Min(s.First, s.Last), Math.Max(s.First, s.Last));
                double length = 0;
                for (int k = 1; k < s.Points.Count; k++) length += Distance(s.Points[k - 1], s.Points[k]);
                P middle = AtLength(s.Points, length / 2);
                if (!seen.TryGetValue(key, out List<P>? middles)) seen.Add(key, middles = new List<P>());
                if (s.First != s.Last && middles.Any(m => Distance(m, middle) <= 1d)) continue;
                middles.Add(middle);
                result.Add(s);
            }
            return result;
        }

        /// <summary>The smallest and largest centre-line radius of a ring <see cref="MarkRings"/> takes for a roundabout.</summary>
        public const double RingMinimumRadiusMetres = 6d, RingMaximumRadiusMetres = 60d;

        /// <summary>How round a ring must be: 4 pi area / perimeter squared (a circle 1, a square block 0.785).</summary>
        public const double RingRoundness = 0.88;

        /// <summary>
        /// Tiles carry no roundabout flag (issue #71: Elk Grove Boulevard / Black Swan Drive came out as
        /// plain streets when the roads came from tiles). A ring of ground-level roads is taken for a
        /// roundabout by its shape: a face of the road network, round (<see cref="RingRoundness"/>,
        /// every point within a fifth of the radius plus 2 m of it), of radius
        /// <see cref="RingMinimumRadiusMetres"/> to <see cref="RingMaximumRadiusMetres"/>, not all service
        /// roads (a car park loop), no slip road in it, not minor streets all of one name (a street
        /// round a green), with three or more roads leaving it outwards (each carriageway counts) and
        /// none inwards, and no other road inside (Davis, San Francisco, Amsterdam: no false rings,
        /// most mapped ones found). Its stretches keep a name only where a name line runs all along
        /// them, and are tagged junction=roundabout and one-way: as the tiles have it when they say
        /// one-way (all round the ring, one way), else counter-clockwise (right-hand traffic).
        /// </summary>
        private static void MarkRings(List<Segment> segments, Dictionary<long, P> nodes)
        {
            bool Road(Segment s) => s.Attr.Brunnel != "bridge" && s.Attr.Brunnel != "tunnel" && s.Attr.OmtClass != "path" && s.Attr.OmtClass != "track"
                && s.First != s.Last;
            // Outgoing half-edges (segment, forward) round each node, by angle.
            var around = new Dictionary<long, List<(int Seg, bool Forward, double Angle)>>();
            for (int i = 0; i < segments.Count; i++)
            {
                if (!Road(segments[i])) continue;
                foreach (bool forward in new[] { true, false })
                {
                    P d = Leaving(segments[i], !forward);
                    long from = forward ? segments[i].First : segments[i].Last;
                    if (!around.TryGetValue(from, out var list)) around[from] = list = new List<(int, bool, double)>();
                    list.Add((i, forward, Math.Atan2(d.Y, d.X)));
                }
            }
            foreach (var list in around.Values) list.Sort((a, b) => a.Angle.CompareTo(b.Angle));
            // Road nodes (not paths: a footway may cross a roundabout's island).
            var nodeIndex = new SpatialHash<long>(GridCell);
            foreach (long n in segments.Where(Road).SelectMany(s => s.Nodes).Distinct()) nodeIndex.Add(nodes[n], n);

            const double maxPerimeter = 2 * Math.PI * RingMaximumRadiusMetres * 1.2;
            var done = new HashSet<(int, bool)>();
            var taken = new HashSet<int>();
            foreach (KeyValuePair<long, List<(int Seg, bool Forward, double Angle)>> start in around.OrderBy(a => a.Key))
                foreach ((int Seg, bool Forward, double _) first in start.Value)
                {
                    if (done.Contains((first.Seg, first.Forward))) continue;
                    // Trace the face on the left of this half-edge: at each node turn into the next edge clockwise from the one arrived by.
                    var face = new List<(int Seg, bool Forward)>();
                    double perimeter = 0;
                    (int Seg, bool Forward) h = (first.Seg, first.Forward);
                    bool closed = false;
                    while (face.Count < 24 && perimeter <= maxPerimeter)
                    {
                        if (!done.Add(h)) { closed = face.Count > 0 && h == face[0]; break; }
                        face.Add(h);
                        Segment s = segments[h.Seg];
                        perimeter += Length(s.Points);
                        long at = h.Forward ? s.Last : s.First;
                        List<(int Seg, bool Forward, double Angle)> outs = around[at];
                        int back = outs.FindIndex(o => o.Seg == h.Seg && o.Forward != h.Forward);
                        var next = outs[(back - 1 + outs.Count) % outs.Count];
                        h = (next.Seg, next.Forward);
                    }
                    if (!closed || face.Count < 2 || face.Any(f => taken.Contains(f.Seg)) || face.Select(f => f.Seg).Distinct().Count() != face.Count) continue;
                    // A ring of service roads is a car park's or a drive-through's loop (Davis, 2nd Street), not a roundabout;
                    // one with a slip road in it is part of an interchange (Amsterdam, Spaklerweg); a ring of minor streets
                    // all of one name is that street round a green (Amsterdam, Brink and van Markenplantsoen).
                    if (face.All(f => segments[f.Seg].Attr.OmtClass == "service")
                        || face.Any(f => segments[f.Seg].Attr.Highway.EndsWith("_link", StringComparison.Ordinal) || segments[f.Seg].Attr.Highway == "construction")) continue;
                    var loopNames = face.Select(f => segments[f.Seg].Name).Where(n => n.Length != 0).Distinct().ToList();
                    if (loopNames.Count == 1 && face.All(f => segments[f.Seg].Attr.OmtClass == "minor")) continue;
                    var ring = new List<P>();
                    foreach ((int seg, bool forward) in face)
                    {
                        List<P> pts = segments[seg].Points;
                        IEnumerable<P> ordered = forward ? pts : Enumerable.Reverse(pts);
                        foreach (P p in ordered) if (ring.Count == 0 || Distance(ring[ring.Count - 1], p) > 1e-6) ring.Add(p);
                    }
                    if (ring.Count < 4) continue;
                    // Area and centroid about the first point (tile metres are millions: the sums would lose the ring).
                    double area = 0, cx = 0, cy = 0, ox = ring[0].X, oy = ring[0].Y;
                    for (int k = 0; k < ring.Count; k++)
                    {
                        P a = ring[k], b = ring[(k + 1) % ring.Count];
                        double ax = a.X - ox, ay = a.Y - oy, bx = b.X - ox, by = b.Y - oy;
                        double cross = ax * by - bx * ay;
                        area += cross; cx += (ax + bx) * cross; cy += (ay + by) * cross;
                    }
                    area /= 2;
                    if (Math.Abs(area) < 1e-6) continue;
                    var centre = new P(ox + cx / (6 * area), oy + cy / (6 * area));
                    double roundness = 4 * Math.PI * Math.Abs(area) / (perimeter * perimeter);
                    if (roundness < RingRoundness) continue;
                    var spread = new List<double>();
                    foreach ((int seg, bool _) in face)
                    {
                        List<P> pts = segments[seg].Points;
                        double length = Length(pts);
                        for (double t = 0; t <= length; t += 2) spread.Add(Distance(AtLength(pts, t), centre));
                    }
                    double radius = spread.Average();
                    if (radius < RingMinimumRadiusMetres || radius > RingMaximumRadiusMetres || spread.Any(d => Math.Abs(d - radius) > radius / 5 + 2)) continue;
                    // Roads leaving the ring: three or more outwards, none inwards.
                    var ringSegs = new HashSet<int>(face.Select(f => f.Seg));
                    var ringNodes = new HashSet<long>(face.SelectMany(f => segments[f.Seg].Nodes));
                    int outwards = 0;
                    bool inwards = false;
                    foreach (long node in face.Select(f => f.Forward ? segments[f.Seg].First : segments[f.Seg].Last))
                        foreach ((int Seg, bool Forward, double _) o in around[node])
                        {
                            if (ringSegs.Contains(o.Seg)) continue;
                            P d = Leaving(segments[o.Seg], !o.Forward), at = nodes[node];
                            if (Dot(d, new P(at.X - centre.X, at.Y - centre.Y)) > 0) outwards++; else inwards = true;
                        }
                    if (outwards < 3 || inwards) continue;
                    if (nodeIndex.NearPoints(centre, radius).Any(n => !ringNodes.Contains(n.Item2) && Distance(n.Item1, centre) < radius * 0.8)) continue;
                    // One way round: the tiles' direction when every stretch is one-way along the ring, else counter-clockwise
                    // on the ground (tile y runs south, so clockwise in tile units: a negative area).
                    bool alongTiles = face.All(f => segments[f.Seg].Attr.OneWay && f.Forward);
                    bool againstTiles = face.All(f => segments[f.Seg].Attr.OneWay && !f.Forward);
                    if (face.Any(f => segments[f.Seg].Attr.OneWay) && !alongTiles && !againstTiles) continue;
                    bool forwardRound = alongTiles || (!againstTiles && area < 0);
                    foreach ((int seg, bool forward) in face)
                    {
                        Segment s = segments[seg];
                        if (forward != forwardRound) { s.Nodes.Reverse(); s.Points.Reverse(); }
                        if (!s.Attr.OneWay)
                            s.Attr = new Attr(s.Attr.OmtClass, s.Attr.Highway, true, s.Attr.Brunnel, s.Attr.Layer, s.Attr.Service, s.Attr.Access, s.Attr.Surface, s.Attr.Railway, s.Attr.Extra);
                        s.Ring = true;
                        // The ring keeps a name only from a name line all along it, not from a street meeting it.
                        if (!s.NamedAllAlong) { s.Name = string.Empty; s.Reference = string.Empty; }
                        taken.Add(seg);
                    }
                }
        }

        private static double Length(List<P> points)
        {
            double length = 0;
            for (int k = 1; k < points.Count; k++) length += Distance(points[k - 1], points[k]);
            return length;
        }

        /// <summary>Gives each stretch the name and ref of the name line it runs along (two of three samples agree).</summary>
        private void Name(List<Segment> segments)
        {
            if (_names.Count == 0) return;
            var index = new SpatialHash<(int Line, int Segment)>(GridCell);
            for (int i = 0; i < _names.Count; i++)
                for (int k = 0; k + 1 < _names[i].Points.Count; k++) index.AddSegment(_names[i].Points[k], _names[i].Points[k + 1], (i, k));
            foreach (Segment segment in segments)
            {
                double length = 0;
                for (int k = 1; k < segment.Points.Count; k++) length += Distance(segment.Points[k - 1], segment.Points[k]);
                double[] samples = length < 20 ? new[] { 0.5 } : new[] { 0.25, 0.5, 0.75 };
                var votes = new Dictionary<(string, string), int>();
                foreach (double f in samples)
                {
                    P p = AtLength(segment.Points, f * length);
                    NameLine? best = null;
                    double bestScore = double.MaxValue;
                    foreach ((int Line, int Segment) seg in index.Near(p, NameSearchMetres))
                    {
                        NameLine line = _names[seg.Line];
                        // A path takes only a path's name: a sidewalk or crossing beside a street is not the street.
                        if (segment.Attr.OmtClass == "path" && line.Class != "path") continue;
                        (double d, double _) = Project(p, line.Points[seg.Segment], line.Points[seg.Segment + 1]);
                        if (d > NameSearchMetres) continue;
                        // Prefer a name line of the same class (a street, not the motorway beside it).
                        double score = d + (line.Class == segment.Attr.OmtClass ? 0 : NameSearchMetres);
                        if (score < bestScore) { bestScore = score; best = line; }
                    }
                    if (best == null) continue;
                    var key = (best.Name, best.Reference);
                    votes[key] = votes.TryGetValue(key, out int n) ? n + 1 : 1;
                }
                int needed = samples.Length == 1 ? 1 : 2;
                KeyValuePair<(string, string), int> winner = votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key.Item1, StringComparer.Ordinal).FirstOrDefault();
                if (winner.Value >= needed)
                {
                    segment.Name = winner.Key.Item1;
                    segment.Reference = winner.Key.Item2;
                    segment.NamedAllAlong = winner.Value == samples.Length;
                }
            }
        }

        /// <summary>
        /// Joins stretches of equal attributes and name (running on, if one-way) into ways: where
        /// only the two meet, at any angle; at a junction, the straightest pairs within 45 degrees,
        /// so a way runs through junctions as an OpenStreetMap way does and a road crossed by a path
        /// is not cut in two where the Detail level leaves the path out.
        /// </summary>
        private static List<Segment> JoinIntoWays(List<Segment> segments)
        {
            var atNode = new Dictionary<long, List<(int, bool)>>();
            for (int i = 0; i < segments.Count; i++)
            {
                Add(atNode, segments[i].First, (i, false));
                Add(atNode, segments[i].Last, (i, true));
            }
            var links = new Dictionary<(int, bool), (int, bool)>();
            foreach (KeyValuePair<long, List<(int Item, bool End)>> node in atNode.OrderBy(n => n.Key))
            {
                List<(int Item, bool End)> here = node.Value;
                var pairs = new List<(double Straight, (int, bool) A, (int, bool) B)>();
                for (int x = 0; x < here.Count; x++)
                    for (int y = x + 1; y < here.Count; y++)
                    {
                        (int Item, bool End) a = here[x], b = here[y];
                        if (a.Item == b.Item) continue;
                        Segment sa = segments[a.Item], sb = segments[b.Item];
                        if (!sa.Attr.Equals(sb.Attr) || sa.Ring != sb.Ring || sa.Name != sb.Name || sa.Reference != sb.Reference) continue;
                        if (sa.Attr.OneWay && a.End == b.End) continue;
                        // Through a junction a way runs on straight ahead (within 45 degrees), as an
                        // OpenStreetMap way does; where nothing else meets, it runs on at any angle.
                        double straight = -Dot(Leaving(sa, a.End), Leaving(sb, b.End));
                        if (here.Count > 2 && straight < Math.Cos(Math.PI / 4)) continue;
                        pairs.Add((straight, a, b));
                    }
                foreach (var pair in pairs.OrderByDescending(p => p.Straight))
                {
                    if (links.ContainsKey(pair.A) || links.ContainsKey(pair.B)) continue;
                    links[pair.A] = pair.B;
                    links[pair.B] = pair.A;
                }
            }
            var result = new List<Segment>();
            foreach (List<(int Item, bool Reversed)> chain in Chains(segments.Count, links))
            {
                Segment first = segments[chain[0].Item];
                // A one-way chain walked against its direction is turned round.
                if (first.Attr.OneWay && chain[0].Reversed)
                {
                    chain.Reverse();
                    for (int k = 0; k < chain.Count; k++) chain[k] = (chain[k].Item, !chain[k].Reversed);
                }
                var ids = new List<long>();
                var points = new List<P>();
                foreach ((int item, bool reversed) in chain)
                {
                    Segment s = segments[item];
                    var n = reversed ? Enumerable.Reverse(s.Nodes).ToList() : s.Nodes;
                    var p = reversed ? Enumerable.Reverse(s.Points).ToList() : s.Points;
                    for (int k = ids.Count == 0 ? 0 : 1; k < n.Count; k++) { ids.Add(n[k]); points.Add(p[k]); }
                }
                // A closed ring stays closed through its first node; a way needs two distinct nodes.
                if (ids.Distinct().Count() < 2) continue;
                result.Add(new Segment(first.Attr, ids, points) { Name = first.Name, Reference = first.Reference, Ring = first.Ring });
            }
            return result;
        }

        /// <summary>The unit direction a stretch leaves one of its ends in, over its first 10 m.</summary>
        private static P Leaving(Segment s, bool fromEnd)
        {
            List<P> pts = s.Points;
            P origin = fromEnd ? pts[pts.Count - 1] : pts[0];
            P target = origin;
            for (int k = 1; k < pts.Count; k++)
            {
                target = fromEnd ? pts[pts.Count - 1 - k] : pts[k];
                if (Distance(origin, target) >= 10) break;
            }
            double d = Distance(origin, target);
            return d == 0 ? new P(0, 0) : new P((target.X - origin.X) / d, (target.Y - origin.Y) / d);
        }

        private static double Dot(P a, P b) => a.X * b.X + a.Y * b.Y;

        private static void Add(Dictionary<long, List<(int, bool)>> map, long key, (int, bool) value)
        {
            if (!map.TryGetValue(key, out List<(int, bool)>? list)) map[key] = list = new List<(int, bool)>();
            list.Add(value);
        }

        // ---- Geometry ---------------------------------------------------------------------------

        private static P At(Line line, double s)
        {
            int k = Math.Min((int)Math.Floor(s), line.Points.Count - 2);
            double t = s - k;
            P a = line.Points[k], b = line.Points[k + 1];
            return new P(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        }

        private static P AtLength(List<P> points, double length)
        {
            for (int k = 1; k < points.Count; k++)
            {
                double d = Distance(points[k - 1], points[k]);
                if (length <= d && d > 0)
                {
                    double t = length / d;
                    return new P(points[k - 1].X + (points[k].X - points[k - 1].X) * t, points[k - 1].Y + (points[k].Y - points[k - 1].Y) * t);
                }
                length -= d;
            }
            return points[points.Count - 1];
        }

        private static double Distance(P a, P b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        /// <summary>Distance from p to segment ab and the parameter of the nearest point.</summary>
        private static (double D, double T) Project(P p, P a, P b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, len = dx * dx + dy * dy;
            double t = len == 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len));
            return (Distance(p, new P(a.X + dx * t, a.Y + dy * t)), t);
        }

        /// <summary>Whether segments ab and cd meet (ends included), and where along each.</summary>
        private static bool Intersect(P a, P b, P c, P d, out double t, out double u)
        {
            t = u = 0;
            double rx = b.X - a.X, ry = b.Y - a.Y, sx = d.X - c.X, sy = d.Y - c.Y;
            double denominator = rx * sy - ry * sx;
            if (Math.Abs(denominator) < 1e-12) return false;
            double qx = c.X - a.X, qy = c.Y - a.Y;
            t = (qx * sy - qy * sx) / denominator;
            u = (qx * ry - qy * rx) / denominator;
            return t >= 0 && t <= 1 && u >= 0 && u <= 1;
        }

        // ---- Types ------------------------------------------------------------------------------

        private readonly struct P
        {
            public P(double x, double y) { X = x; Y = y; }
            public double X { get; }
            public double Y { get; }
        }

        private sealed class Line
        {
            public Line(Attr attr, int tile) { Attr = attr; Tile = tile; }
            public Attr Attr { get; }
            public int Tile { get; }
            public List<P> Points { get; } = new List<P>();
            public bool CutStart { get; set; }
            public bool CutEnd { get; set; }
        }

        private sealed class NameLine
        {
            public NameLine(string omtClass, string name, string reference, List<P> points)
            {
                Class = omtClass; Name = name; Reference = reference; Points = points;
            }
            public string Class { get; }
            public string Name { get; }
            public string Reference { get; }
            public List<P> Points { get; }
        }

        /// <summary>What a piece of road is, as far as tiles say; pieces join only when all of it is equal.</summary>
        private sealed class Attr : IEquatable<Attr>
        {
            public Attr(string omtClass, string highway, bool oneWay, string brunnel, int? layer, string service, string access, string surface, bool railway = false, string extra = "")
            {
                OmtClass = omtClass; Highway = highway; OneWay = oneWay; Brunnel = brunnel; Layer = layer;
                Service = service; Access = access; Surface = surface; Railway = railway; Extra = extra;
            }

            /// <summary>Whether <see cref="Highway"/> holds a railway value (a rail reader).</summary>
            public bool Railway { get; }

            /// <summary>Further tags (paths only), as key=value lines in a fixed order.</summary>
            public string Extra { get; }

            public string OmtClass { get; }
            public string Highway { get; }
            public bool OneWay { get; }
            public string Brunnel { get; }
            public int? Layer { get; }
            public string Service { get; }
            public string Access { get; }
            public string Surface { get; }

            /// <summary>Bridges, tunnels and ground roads on one layer meet at grade; others pass over or under.</summary>
            public bool SameLevel(Attr other) => Level == other.Level && (Layer ?? 0) == (other.Layer ?? 0);

            private int Level => Brunnel == "bridge" ? 1 : Brunnel == "tunnel" ? -1 : 0;

            public bool Equals(Attr? o) => o != null && OmtClass == o.OmtClass && Highway == o.Highway && OneWay == o.OneWay && Brunnel == o.Brunnel
                && Layer == o.Layer && Service == o.Service && Access == o.Access && Surface == o.Surface && Railway == o.Railway && Extra == o.Extra;

            public override bool Equals(object? obj) => Equals(obj as Attr);

            public override int GetHashCode() => (Highway, OneWay, Brunnel, Layer, Service).GetHashCode();
        }

        /// <summary>A grid of buckets for nearby-point and nearby-segment searches, in metres.</summary>
        private sealed class SpatialHash<T>
        {
            private readonly double _cell;
            private readonly Dictionary<(long, long), List<(P, P, T)>> _cells = new Dictionary<(long, long), List<(P, P, T)>>();
            private readonly List<(P, T)> _points = new List<(P, T)>();

            public SpatialHash(double cell) { _cell = cell; }

            private (long, long) Key(double x, double y) => ((long)Math.Floor(x / _cell), (long)Math.Floor(y / _cell));

            public void Add(P p, T value)
            {
                _points.Add((p, value));
                AddTo(Key(p.X, p.Y), (p, p, value));
            }

            public void AddSegment(P a, P b, T value)
            {
                (long x0, long y0) = Key(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y));
                (long x1, long y1) = Key(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
                for (long x = x0; x <= x1; x++)
                    for (long y = y0; y <= y1; y++) AddTo((x, y), (a, b, value));
            }

            private void AddTo((long, long) key, (P, P, T) entry)
            {
                if (!_cells.TryGetValue(key, out List<(P, P, T)>? list)) _cells[key] = list = new List<(P, P, T)>();
                list.Add(entry);
            }

            public IEnumerable<(P, T)> All() => _points;

            /// <summary>Entries in the cells within <paramref name="radius"/> of p (a superset; callers check the distance); each once.</summary>
            public IEnumerable<T> Near(P p, double radius) => NearEntries(p, radius).Select(e => e.Item3);

            public IEnumerable<(P, T)> NearPoints(P p, double radius) => NearEntries(p, radius).Select(e => (e.Item1, e.Item3));

            private IEnumerable<(P, P, T)> NearEntries(P p, double radius)
            {
                (long x0, long y0) = Key(p.X - radius, p.Y - radius);
                (long x1, long y1) = Key(p.X + radius, p.Y + radius);
                var seen = new HashSet<T>();
                for (long x = x0; x <= x1; x++)
                    for (long y = y0; y <= y1; y++)
                        if (_cells.TryGetValue((x, y), out List<(P, P, T)>? list))
                            foreach ((P, P, T) e in list)
                                if (seen.Add(e.Item3)) yield return e;
            }

            /// <summary>Every pair of segments sharing a cell, each pair once.</summary>
            public IEnumerable<(T, T)> Pairs()
            {
                var seen = new HashSet<(T, T)>();
                foreach (KeyValuePair<(long, long), List<(P, P, T)>> cell in _cells.OrderBy(c => c.Key))
                {
                    List<(P, P, T)> list = cell.Value;
                    for (int i = 0; i < list.Count; i++)
                        for (int j = i + 1; j < list.Count; j++)
                            if (seen.Add((list[i].Item3, list[j].Item3)) && seen.Add((list[j].Item3, list[i].Item3)))
                                yield return (list[i].Item3, list[j].Item3);
                }
            }
        }
    }
}
