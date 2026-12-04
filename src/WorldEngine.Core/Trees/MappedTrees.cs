using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Net.Http;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Trees
{
    /// <summary>Whether a mapped wood is of broadleaved or needle trees (OpenStreetMap leaf_type).</summary>
    public enum MappedLeaf : byte
    {
        Unknown,
        Broadleaf,
        Conifer,
        Mixed
    }

    /// <summary>
    /// What OpenStreetMap says about the trees of a place, on a grid over the map (2026-12-02): the leaf type of
    /// woods and forests (leaf_type), the trees of orchards (trees=, produce=) and the genus of single mapped trees
    /// and tree rows (genus, species, taxon). Before, the kind of every tree came from the climate alone, and Davis
    /// was planted like the Mediterranean coast. Where the map says nothing the climate still decides.
    /// </summary>
    /// <remarks>
    /// Coverage differs by country: leaf types are well mapped in much of Europe, single trees where a city's tree
    /// register was imported. Multipolygon woods are read by their closed outer ways only (holes are not cut out).
    /// </remarks>
    public sealed class MappedTrees
    {
        public const double CellMetres = 24d;
        /// <summary>A single mapped tree speaks for the trees planted this near to it.</summary>
        public const double TreeReachMetres = 36d;
        private const string QueryContractVersion = "worldengine-mapped-trees/1";
        private const string CacheEpoch = "worldengine-mapped-trees/1";

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(new ProviderId("openstreetmap"), new DatasetId("osm-tree-types"), OpenStreetMapTransportProvider.DatasetVersion,
            new[] { ProviderLayerKind.Vegetation }, ProviderCoverage.Global, null, ProviderAuthorityTier.Community, 0, CredentialRequirement.None,
            new RateLimitPolicy(1, TimeSpan.FromSeconds(2), 5, TimeSpan.FromSeconds(120), 128L * 1024L * 1024L),
            new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright", "© OpenStreetMap contributors"),
            new Dictionary<string, string> { { "format", "OSM XML 0.6" }, { "semantics", "leaf_type,trees,produce,genus,species,taxon" }, { "queryContract", QueryContractVersion } });

        private readonly int _n;
        private readonly double _half;
        private readonly byte[] _leaf;
        private readonly byte[] _genus; // TreeGenus + 1; 0 where the map names none

        private MappedTrees(double mapSizeMetres)
        {
            _n = Math.Max(1, (int)Math.Ceiling(mapSizeMetres / CellMetres));
            _half = mapSizeMetres / 2d;
            _leaf = new byte[_n * _n];
            _genus = new byte[_n * _n];
        }

        /// <summary>Woods and forests with a leaf type, orchards with a known tree, single trees and rows with a genus or leaf type.</summary>
        public int Woods { get; private set; }
        public int Orchards { get; private set; }
        public int Trees { get; private set; }
        /// <summary>Multipolygon woods whose outline could not be read (no closed outer way).</summary>
        public int NotRead { get; private set; }

        public bool IsEmpty => Woods == 0 && Orchards == 0 && Trees == 0;

        private int Cell(double x, double z)
        {
            int c = (int)Math.Floor((x + _half) / CellMetres), r = (int)Math.Floor((z + _half) / CellMetres);
            return c < 0 || r < 0 || c >= _n || r >= _n ? -1 : r * _n + c;
        }

        /// <summary>The mapped leaf type at a point of the map (CS2 metres from the centre).</summary>
        public MappedLeaf LeafAt(double x, double z)
        {
            int cell = Cell(x, z);
            return cell < 0 ? MappedLeaf.Unknown : (MappedLeaf)_leaf[cell];
        }

        /// <summary>The mapped genus at a point, or null where the map names none.</summary>
        public TreeGenus? GenusAt(double x, double z)
        {
            int cell = Cell(x, z);
            return cell < 0 || _genus[cell] == 0 ? (TreeGenus?)null : (TreeGenus)(_genus[cell] - 1);
        }

        /// <summary>"12 woods with a leaf type, 3 orchards with a known tree, 240 single trees and rows with a genus".</summary>
        public string Summary() =>
            Woods + " woods and forests with a mapped leaf type, " + Orchards + " orchards with a mapped tree, " + Trees + " single trees and tree rows with a mapped genus or leaf type"
            + (NotRead > 0 ? "; " + NotRead + " woods mapped as multipolygons without a closed outline were not read" : string.Empty);

        /// <summary>The mapped tree types over the map from OpenStreetMap (Overpass); throws when the download fails.</summary>
        internal static async Task<MappedTrees> DownloadAsync(MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            Uri[] endpoints = OverpassEndpointPool.Resolve(OpenStreetMapTransportProvider.DefaultEndpoint, OpenStreetMapTransportProvider.DefaultEndpoint);
            GeographicEnvelope envelope = context.ProviderQueryEnvelope;
            var mapped = new MappedTrees(context.GeometryProfile.Cs2WidthMeters);
            RoadPoint Project(double lat, double lon)
            {
                Cs2HorizontalCoordinate c = context.RealToCS2(new Wgs84Coordinate(lat, lon));
                return new RoadPoint(c.X, c.Z);
            }
            foreach (LongitudeInterval interval in envelope.LongitudeIntervals)
            {
                string bbox = F(envelope.SouthDegrees) + "," + F(interval.WestDegrees) + "," + F(envelope.NorthDegrees) + "," + F(interval.EastDegrees);
                string query = Query(bbox);
                var identity = new ProviderRequestIdentity(Descriptor, "POST", "overpass-bbox/" + bbox, new Dictionary<string, string>
                {
                    { "format", "osm-xml-0.6" }, { "queryContract", QueryContractVersion }, { "querySha256", Sha256(query) }, { "cacheEpoch", CacheEpoch }
                });
                SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, endpoints, server => Post(server, query)), token).ConfigureAwait(false);
                if (!response.Succeeded) throw new IOException(response.Failure);
                using (Stream stream = response.OpenRead()) mapped.Read(stream, Project, token);
            }
            return mapped;
        }

        internal static string Query(string bbox)
        {
            var b = new StringBuilder("[out:xml][timeout:120];\n(");
            foreach (string kind in new[] { "way", "relation" })
            {
                b.Append("\n  ").Append(kind).Append("[\"natural\"=\"wood\"][\"leaf_type\"](").Append(bbox).Append(");");
                b.Append("\n  ").Append(kind).Append("[\"landuse\"=\"forest\"][\"leaf_type\"](").Append(bbox).Append(");");
                b.Append("\n  ").Append(kind).Append("[\"landuse\"=\"orchard\"][\"trees\"](").Append(bbox).Append(");");
                b.Append("\n  ").Append(kind).Append("[\"landuse\"=\"orchard\"][\"produce\"](").Append(bbox).Append(");");
            }
            foreach (string tag in new[] { "genus", "species", "taxon", "leaf_type" })
            {
                b.Append("\n  node[\"natural\"=\"tree\"][\"").Append(tag).Append("\"](").Append(bbox).Append(");");
                b.Append("\n  way[\"natural\"=\"tree_row\"][\"").Append(tag).Append("\"](").Append(bbox).Append(");");
            }
            return b.Append("\n);\n(._;>;);\nout body;\n").ToString();
        }

        /// <summary>A grid from an OpenStreetMap XML answer (for tests and the download).</summary>
        internal static MappedTrees FromXml(Stream stream, double mapSizeMetres, Func<double, double, RoadPoint> project, CancellationToken token)
        {
            var mapped = new MappedTrees(mapSizeMetres);
            mapped.Read(stream, project, token);
            return mapped;
        }

        private void Read(Stream stream, Func<double, double, RoadPoint> project, CancellationToken token)
        {
            var nodes = new Dictionary<long, RoadPoint>();
            var taggedNodes = new List<(long Id, Dictionary<string, string> Tags)>();
            var ways = new Dictionary<long, (List<long> Refs, Dictionary<string, string> Tags)>();
            var relations = new List<(List<long> Outer, Dictionary<string, string> Tags)>();
            using (XmlReader x = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
            {
                long id = 0;
                string element = string.Empty;
                Dictionary<string, string>? tags = null;
                List<long>? refs = null, outer = null;
                void Close()
                {
                    if (element == "node" && tags != null && tags.Count > 0) taggedNodes.Add((id, tags));
                    else if (element == "way" && refs != null) ways[id] = (refs, tags ?? new Dictionary<string, string>());
                    else if (element == "relation" && outer != null && tags != null) relations.Add((outer, tags));
                    element = string.Empty; tags = null; refs = null; outer = null;
                }
                while (x.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (x.NodeType == XmlNodeType.EndElement) { if (x.Name == element) Close(); continue; }
                    if (x.NodeType != XmlNodeType.Element) continue;
                    switch (x.Name)
                    {
                        case "node":
                        case "way":
                        case "relation":
                            if (element.Length > 0) Close();
                            element = x.Name;
                            id = long.Parse(x.GetAttribute("id"), CultureInfo.InvariantCulture);
                            tags = new Dictionary<string, string>(StringComparer.Ordinal);
                            if (element == "node")
                                nodes[id] = project(double.Parse(x.GetAttribute("lat"), CultureInfo.InvariantCulture), double.Parse(x.GetAttribute("lon"), CultureInfo.InvariantCulture));
                            else if (element == "way") refs = new List<long>();
                            else outer = new List<long>();
                            if (x.IsEmptyElement) Close();
                            break;
                        case "nd":
                            refs?.Add(long.Parse(x.GetAttribute("ref"), CultureInfo.InvariantCulture));
                            break;
                        case "member":
                            if (outer != null && x.GetAttribute("type") == "way" && x.GetAttribute("role") != "inner")
                                outer.Add(long.Parse(x.GetAttribute("ref"), CultureInfo.InvariantCulture));
                            break;
                        case "tag":
                            if (tags != null) tags[x.GetAttribute("k") ?? string.Empty] = x.GetAttribute("v") ?? string.Empty;
                            break;
                    }
                }
                if (element.Length > 0) Close();
            }

            List<RoadPoint>? Ring(List<long> refs)
            {
                if (refs.Count < 4 || refs[0] != refs[refs.Count - 1]) return null;
                var ring = new List<RoadPoint>(refs.Count);
                foreach (long r in refs) { if (!nodes.TryGetValue(r, out RoadPoint p)) return null; ring.Add(p); }
                return ring;
            }
            void Area(Dictionary<string, string> tags, IEnumerable<List<RoadPoint>> rings)
            {
                bool orchard = tags.TryGetValue("landuse", out string? landuse) && landuse == "orchard";
                MappedLeaf leaf = orchard ? MappedLeaf.Unknown : LeafOf(tags);
                TreeGenus? genus = orchard ? OrchardGenus(tags) : GenusOf(tags);
                if (leaf == MappedLeaf.Unknown && genus == null) return;
                bool any = false;
                foreach (List<RoadPoint> ring in rings) any |= Fill(ring, leaf, genus);
                if (!any) return;
                if (orchard) Orchards++; else Woods++;
            }
            // Areas first, in a fixed order; single trees after them, so a named tree speaks for its spot inside a wood.
            foreach (var way in ways.OrderBy(w => w.Key))
            {
                if (way.Value.Tags.Count == 0 || IsTreeRow(way.Value.Tags)) continue;
                List<RoadPoint>? ring = Ring(way.Value.Refs);
                if (ring != null) Area(way.Value.Tags, new[] { ring });
            }
            foreach (var relation in relations)
            {
                List<RoadPoint>[] rings = relation.Outer.Select(w => ways.TryGetValue(w, out var way) ? Ring(way.Refs) : null).Where(r => r != null).Select(r => r!).ToArray();
                if (rings.Length == 0) { if (LeafOf(relation.Tags) != MappedLeaf.Unknown) NotRead++; continue; }
                Area(relation.Tags, rings);
            }
            foreach (var way in ways.OrderBy(w => w.Key))
            {
                if (!IsTreeRow(way.Value.Tags)) continue;
                MappedLeaf leaf = LeafOf(way.Value.Tags);
                TreeGenus? genus = GenusOf(way.Value.Tags);
                if (leaf == MappedLeaf.Unknown && genus == null) continue;
                bool any = false;
                // Along the row, not only at its mapped corners.
                RoadPoint[] line = way.Value.Refs.Where(nodes.ContainsKey).Select(r => nodes[r]).ToArray();
                for (int k = 0; k < line.Length; k++)
                {
                    any |= Stamp(line[k], leaf, genus);
                    if (k + 1 == line.Length) break;
                    double dx = line[k + 1].X - line[k].X, dz = line[k + 1].Z - line[k].Z;
                    int steps = (int)Math.Floor(Math.Sqrt(dx * dx + dz * dz) / CellMetres);
                    for (int step = 1; step <= steps; step++)
                        any |= Stamp(new RoadPoint(line[k].X + dx * step / (steps + 1), line[k].Z + dz * step / (steps + 1)), leaf, genus);
                }
                if (any) Trees++;
            }
            foreach (var node in taggedNodes.OrderBy(t => t.Id))
            {
                if (!node.Tags.TryGetValue("natural", out string? natural) || natural != "tree") continue;
                MappedLeaf leaf = LeafOf(node.Tags);
                TreeGenus? genus = GenusOf(node.Tags);
                if (leaf == MappedLeaf.Unknown && genus == null) continue;
                if (Stamp(nodes[node.Id], leaf, genus)) Trees++;
            }
        }

        private static bool IsTreeRow(Dictionary<string, string> tags) => tags.TryGetValue("natural", out string? natural) && natural == "tree_row";

        private void Set(int cell, MappedLeaf leaf, TreeGenus? genus)
        {
            if (genus is TreeGenus g)
            {
                _genus[cell] = (byte)((int)g + 1);
                if (leaf == MappedLeaf.Unknown) leaf = SpeciesNames.IsConifer(g) ? MappedLeaf.Conifer : MappedLeaf.Broadleaf;
            }
            if (leaf != MappedLeaf.Unknown) _leaf[cell] = (byte)leaf;
        }

        // Even-odd fill of the cells whose centres lie in the ring.
        private bool Fill(List<RoadPoint> ring, MappedLeaf leaf, TreeGenus? genus)
        {
            double minZ = ring.Min(p => p.Z), maxZ = ring.Max(p => p.Z);
            int r0 = Math.Max(0, (int)Math.Floor((minZ + _half) / CellMetres)), r1 = Math.Min(_n - 1, (int)Math.Floor((maxZ + _half) / CellMetres));
            bool any = false;
            var crossings = new List<double>();
            for (int r = r0; r <= r1; r++)
            {
                double z = (r + 0.5) * CellMetres - _half;
                crossings.Clear();
                for (int i = 0; i + 1 < ring.Count; i++)
                {
                    RoadPoint a = ring[i], b = ring[i + 1];
                    if ((a.Z <= z) == (b.Z <= z)) continue;
                    crossings.Add(a.X + (z - a.Z) / (b.Z - a.Z) * (b.X - a.X));
                }
                crossings.Sort();
                for (int k = 0; k + 1 < crossings.Count; k += 2)
                {
                    int c0 = Math.Max(0, (int)Math.Ceiling((crossings[k] + _half) / CellMetres - 0.5)), c1 = Math.Min(_n - 1, (int)Math.Floor((crossings[k + 1] + _half) / CellMetres - 0.5));
                    for (int c = c0; c <= c1; c++) { Set(r * _n + c, leaf, genus); any = true; }
                }
            }
            return any;
        }

        private bool Stamp(RoadPoint at, MappedLeaf leaf, TreeGenus? genus)
        {
            bool any = false;
            int reach = (int)Math.Ceiling(TreeReachMetres / CellMetres);
            int c0 = (int)Math.Floor((at.X + _half) / CellMetres), r0 = (int)Math.Floor((at.Z + _half) / CellMetres);
            for (int r = r0 - reach; r <= r0 + reach; r++)
                for (int c = c0 - reach; c <= c0 + reach; c++)
                {
                    if (r < 0 || c < 0 || r >= _n || c >= _n) continue;
                    double x = (c + 0.5) * CellMetres - _half, z = (r + 0.5) * CellMetres - _half;
                    if ((x - at.X) * (x - at.X) + (z - at.Z) * (z - at.Z) > TreeReachMetres * TreeReachMetres) continue;
                    Set(r * _n + c, leaf, genus);
                    any = true;
                }
            return any;
        }

        internal static MappedLeaf LeafOf(Dictionary<string, string> tags)
        {
            if (!tags.TryGetValue("leaf_type", out string? value)) return MappedLeaf.Unknown;
            switch (value.Trim().ToLowerInvariant())
            {
                case "broadleaved": return MappedLeaf.Broadleaf;
                case "needleleaved": return MappedLeaf.Conifer;
                case "mixed": return MappedLeaf.Mixed;
                default: return MappedLeaf.Unknown;
            }
        }

        /// <summary>Botanical and English genus names the game has a tree for.</summary>
        private static readonly (string Name, TreeGenus Genus)[] GenusNames =
        {
            ("quercus", TreeGenus.Oak), ("oak", TreeGenus.Oak), ("betula", TreeGenus.Birch), ("birch", TreeGenus.Birch), ("alnus", TreeGenus.Alder), ("alder", TreeGenus.Alder),
            ("castanea", TreeGenus.Chestnut), ("aesculus", TreeGenus.Chestnut), ("chestnut", TreeGenus.Chestnut), ("populus", TreeGenus.Poplar), ("poplar", TreeGenus.Poplar),
            ("carya", TreeGenus.Hickory), ("juglans", TreeGenus.Hickory), ("hickory", TreeGenus.Hickory), ("tilia", TreeGenus.Linden), ("linden", TreeGenus.Linden), ("lime", TreeGenus.Linden),
            ("platanus", TreeGenus.Plane), ("plane", TreeGenus.Plane), ("sycamore", TreeGenus.Plane), ("picea", TreeGenus.Spruce), ("abies", TreeGenus.Spruce), ("spruce", TreeGenus.Spruce), ("fir", TreeGenus.Spruce),
            ("pinus", TreeGenus.Pine), ("pine", TreeGenus.Pine), ("olea", TreeGenus.Olive), ("olive", TreeGenus.Olive), ("cherry", TreeGenus.Cherry),
            ("cupressus", TreeGenus.Cypress), ("cypress", TreeGenus.Cypress), ("acer", TreeGenus.Maple), ("maple", TreeGenus.Maple), ("eucalyptus", TreeGenus.Eucalyptus),
            ("ficus", TreeGenus.Fig), ("fig", TreeGenus.Fig), ("phoenix", TreeGenus.Palm), ("washingtonia", TreeGenus.Palm), ("cocos", TreeGenus.Palm), ("roystonea", TreeGenus.Palm), ("sabal", TreeGenus.Palm), ("palm", TreeGenus.Palm),
            ("bambusa", TreeGenus.Bamboo), ("phyllostachys", TreeGenus.Bamboo), ("bamboo", TreeGenus.Bamboo), ("yucca", TreeGenus.Succulent), ("agave", TreeGenus.Succulent), ("cordyline", TreeGenus.CabbageTree),
        };

        private static readonly string[] FloweringCherries = { "serrulata", "yedoensis", "subhirtella", "sargentii", "campanulata", "speciosa", "jamasakura", "kanzan" };

        /// <summary>The game's genus for a mapped tree (genus, then the first word of species or taxon), or null when the game has none for it.</summary>
        internal static TreeGenus? GenusOf(Dictionary<string, string> tags)
        {
            foreach (string key in new[] { "genus", "genus:en", "species", "taxon", "species:en" })
            {
                if (!tags.TryGetValue(key, out string? value) || value.Trim().Length == 0) continue;
                // Prunus is plums, almonds and peaches as well: only its flowering cherries are the game's cherry blossom.
                string lower = value.Trim().ToLowerInvariant();
                if (lower.StartsWith("prunus", StringComparison.Ordinal))
                {
                    if (FloweringCherries.Any(c => lower.Contains(c))) return TreeGenus.Cherry;
                    continue;
                }
                string first = value.Trim().Split(' ', ';', ',')[0].ToLowerInvariant(), last = value.Trim().Split(' ', ';', ',').Last().ToLowerInvariant();
                foreach ((string name, TreeGenus genus) in GenusNames)
                    if (first == name || (key.EndsWith(":en", StringComparison.Ordinal) && last == name)) return genus;
            }
            return null;
        }

        /// <summary>An orchard's tree: olive, or any other fruit or nut tree (the game's apple tree stands for those); null when the map does not say.</summary>
        internal static TreeGenus? OrchardGenus(Dictionary<string, string> tags)
        {
            string value = ((tags.TryGetValue("trees", out string? trees) ? trees : string.Empty) + ";" + (tags.TryGetValue("produce", out string? produce) ? produce : string.Empty)).ToLowerInvariant();
            if (value.Trim(';').Length == 0) return null;
            if (value.Contains("olive")) return TreeGenus.Olive;
            // (A cherry orchard too: the game's cherry is the pink ornamental tree, not a fruit tree.)
            return TreeGenus.Other;
        }

        private static string F(double value) => value.ToString("0.#######", CultureInfo.InvariantCulture);

        private static string Sha256(string text)
        {
            using (SHA256 sha = SHA256.Create()) return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        private static HttpRequestMessage Post(Uri server, string query)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, server);
            request.Headers.TryAddWithoutValidation("Accept", "application/xml");
            request.Headers.TryAddWithoutValidation("User-Agent", ClientIdentity.UserAgent);
            request.Content = new StringContent("data=" + Uri.EscapeDataString(query), Encoding.UTF8, "application/x-www-form-urlencoded");
            return request;
        }
    }
}
