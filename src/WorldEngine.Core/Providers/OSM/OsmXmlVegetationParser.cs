using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Vegetation;

namespace WorldEngine.Core.Providers.OSM
{
    public enum OsmVegetationParseFailureKind
    {
        InvalidXml,
        InvalidElement,
        DuplicateSourceId,
        DanglingReference,
        BrokenMultipolygon,
        UnsupportedMemberType
    }

    public sealed class OsmVegetationParseException : Exception
    {
        public OsmVegetationParseException(OsmVegetationParseFailureKind kind, string message, Exception? inner = null) : base(message, inner) { Kind = kind; }
        public OsmVegetationParseFailureKind Kind { get; }
    }

    /// <summary>
    /// Deterministic OSM 0.6 vector vegetation parser. It intentionally handles only
    /// supported polygon/multipolygon land-cover semantics and retains exact positive
    /// OSM way/relation lineage. It never invents density or species evidence.
    /// </summary>
    public sealed class OsmXmlVegetationParser
    {
        public const string ProviderId = "openstreetmap-vegetation";
        public const string DatasetId = "osm-landcover";
        public const string DatasetVersion = "osm-api-0.6-live";
        public const int AuthorityRank = 400;

        public VegetationModel Parse(Stream stream, MapCoordinateContext context, System.Threading.CancellationToken token = default(System.Threading.CancellationToken))
        {
            if (stream == null || !stream.CanRead) throw new ArgumentException("Readable OSM vegetation stream required.", nameof(stream));
            if (context == null) throw new ArgumentNullException(nameof(context));
            Dictionary<long, RawNode> nodes = new Dictionary<long, RawNode>();
            Dictionary<long, RawWay> ways = new Dictionary<long, RawWay>();
            Dictionary<long, RawRelation> relations = new Dictionary<long, RawRelation>();
            try
            {
                XmlReaderSettings settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true, IgnoreWhitespace = true, CloseInput = false };
                using (XmlReader reader = XmlReader.Create(stream, settings))
                {
                    reader.MoveToContent();
                    if (!StringComparer.Ordinal.Equals(reader.Name, "osm")) throw new OsmVegetationParseException(OsmVegetationParseFailureKind.InvalidXml, "OSM vegetation document root must be osm.");
                    while (reader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        if (reader.NodeType != XmlNodeType.Element) continue;
                        if (reader.Name == "node")
                        {
                            RawNode n = ReadNode(reader, token); Add(nodes, n.Id, n, "node");
                        }
                        else if (reader.Name == "way")
                        {
                            RawWay w = ReadWay(reader, token); Add(ways, w.Id, w, "way");
                        }
                        else if (reader.Name == "relation")
                        {
                            RawRelation r = ReadRelation(reader, token); Add(relations, r.Id, r, "relation");
                        }
                    }
                }
            }
            catch (OsmVegetationParseException) { throw; }
            catch (XmlException ex) { throw new OsmVegetationParseException(OsmVegetationParseFailureKind.InvalidXml, "Malformed OSM vegetation XML.", ex); }

            List<VegetationRegion> regions = new List<VegetationRegion>();
            List<VegetationSourceDisposition> dispositions = new List<VegetationSourceDisposition>();
            HashSet<long> relationMemberWays = new HashSet<long>();
            HashSet<long> invalidRelationMemberWays = new HashSet<long>();
            HashSet<long> outsideRelationMemberWays = new HashSet<long>();
            HashSet<long> representedWays = new HashSet<long>();
            HashSet<long> representedRelations = new HashSet<long>();
            HashSet<long> outsideRelations = new HashSet<long>();
            Dictionary<long, string> invalidRelationReasons = new Dictionary<long, string>();

            foreach (RawRelation relation in relations.Values.OrderBy(x => x.Id))
            {
                if (!IsVegetationMultipolygon(relation.Tags, out VegetationClass cls)) continue;
                List<RawWay> outer = new List<RawWay>(), inner = new List<RawWay>();
                foreach (RawMember member in relation.Members)
                {
                    if (!StringComparer.Ordinal.Equals(member.Type, "way"))
                    {
                        invalidRelationReasons[relation.Id] = "vegetation multipolygon contains unsupported nested member type " + member.Type;
                        continue;
                    }
                    if (!ways.TryGetValue(member.Ref, out RawWay? way)) throw new OsmVegetationParseException(OsmVegetationParseFailureKind.DanglingReference, "Vegetation relation references missing way " + member.Ref.ToString(CultureInfo.InvariantCulture) + ".");
                    relationMemberWays.Add(way.Id);
                    if (member.Role == "outer" || member.Role.Length == 0) outer.Add(way);
                    else if (member.Role == "inner") inner.Add(way);
                    else invalidRelationReasons[relation.Id] = "vegetation multipolygon contains unsupported member role " + member.Role;
                }
                if (invalidRelationReasons.ContainsKey(relation.Id))
                {
                    foreach (RawWay memberWay in outer.Concat(inner)) invalidRelationMemberWays.Add(memberWay.Id);
                    continue;
                }
                List<RingAssembly> outers;
                List<RingAssembly> inners;
                try
                {
                    outers = AssembleRings(outer);
                    inners = AssembleRings(inner);
                }
                catch (OsmVegetationParseException ex) when (ex.Kind == OsmVegetationParseFailureKind.BrokenMultipolygon)
                {
                    invalidRelationReasons[relation.Id] = "vegetation multipolygon source topology is not closable: " + ex.Message;
                    foreach (RawWay memberWay in outer.Concat(inner)) invalidRelationMemberWays.Add(memberWay.Id);
                    continue;
                }
                bool relationEmitted = false;
                int ordinal = 0;
                foreach (RingAssembly outerRing in outers)
                {
                    List<VegetationRing> rings = new List<VegetationRing>();
                    VegetationRing? outerCanonical = BuildRing(context, nodes, relation.Id, ordinal, VegetationRingRole.Outer, outerRing);
                    if (outerCanonical == null) { ordinal++; continue; }
                    rings.Add(outerCanonical);
                    foreach (RingAssembly innerRing in inners)
                    {
                        VegetationRing? innerCanonical = BuildRing(context, nodes, relation.Id, ordinal, VegetationRingRole.Inner, innerRing);
                        if (innerCanonical != null && PointInside(outerCanonical, innerCanonical.Vertices[0].Local)) rings.Add(innerCanonical);
                    }
                    VegetationSourceReference relationRef = new VegetationSourceReference(VegetationSourceFamily.OsmVector, "relation", relation.Id.ToString(CultureInfo.InvariantCulture));
                    List<VegetationSourceReference> lineage = new List<VegetationSourceReference> { relationRef };
                    lineage.AddRange(outerRing.WayIds.Concat(inners.SelectMany(x => x.WayIds)).Distinct().OrderBy(x => x).Select(x => new VegetationSourceReference(VegetationSourceFamily.OsmVector, "way", x.ToString(CultureInfo.InvariantCulture))));
                    VegetationSourceEvidence evidence = Evidence(lineage, relation.Tags);
                    string stableId = "veg:osm:relation:" + relation.Id.ToString(CultureInfo.InvariantCulture) + ":part:" + ordinal.ToString("D6", CultureInfo.InvariantCulture);
                    regions.Add(new VegetationRegion(stableId, cls, VegetationGeometryKind.Polygon, rings, new[] { evidence }, VegetationRegionDisposition.AcceptedPrimary, "OSM multipolygon vegetation semantics"));
                    relationEmitted = true;
                    representedRelations.Add(relation.Id);
                    foreach (long id in lineage.Where(x => x.ElementType == "way").Select(x => long.Parse(x.StableSourceId, CultureInfo.InvariantCulture))) representedWays.Add(id);
                    ordinal++;
                }
                if (!relationEmitted)
                {
                    outsideRelations.Add(relation.Id);
                    foreach (RawMember member in relation.Members.Where(m => StringComparer.Ordinal.Equals(m.Type, "way"))) outsideRelationMemberWays.Add(member.Ref);
                }
            }

            foreach (RawWay way in ways.Values.OrderBy(x => x.Id))
            {
                if (relationMemberWays.Contains(way.Id)) continue;
                if (!VegetationClassMapper.TryMapOsm(way.Tags, out VegetationClass cls)) continue;
                EnsureNodes(nodes, way);
                if (way.NodeIds.Count < 4 || way.NodeIds[0] != way.NodeIds[way.NodeIds.Count - 1])
                {
                    dispositions.Add(new VegetationSourceDisposition("osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, VegetationSourceDispositionKind.Invalid, "vegetation area way is not an explicitly closed source polygon"));
                    continue;
                }
                List<Wgs84Coordinate> source = way.NodeIds.Select(id => nodes[id].Coordinate).ToList();
                IReadOnlyList<VegetationVertex> clipped = VegetationGeometry.ClipRingToAoi(context, source);
                if (clipped.Count == 0)
                {
                    dispositions.Add(new VegetationSourceDisposition("osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, VegetationSourceDispositionKind.OutsideAoi, "vegetation source polygon lies outside canonical AOI"));
                    continue;
                }
                VegetationSourceReference wayRef = new VegetationSourceReference(VegetationSourceFamily.OsmVector, "way", way.Id.ToString(CultureInfo.InvariantCulture));
                VegetationRing ring = new VegetationRing("veg:ring:osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationRingRole.Outer, clipped, new[] { wayRef });
                VegetationSourceEvidence evidence = Evidence(new[] { wayRef }, way.Tags);
                string stableId = "veg:osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture) + ":part:000000";
                regions.Add(new VegetationRegion(stableId, cls, VegetationGeometryKind.Polygon, new[] { ring }, new[] { evidence }, VegetationRegionDisposition.AcceptedPrimary, "OSM closed-way vegetation semantics"));
                representedWays.Add(way.Id);
            }

            foreach (RawWay way in ways.Values.OrderBy(x => x.Id))
            {
                bool candidate = VegetationClassMapper.TryMapOsm(way.Tags, out _);
                if (representedWays.Contains(way.Id)) dispositions.Add(new VegetationSourceDisposition("osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, VegetationSourceDispositionKind.RepresentedPrimary, "represented canonical OSM vegetation way"));
                else if (outsideRelationMemberWays.Contains(way.Id)) dispositions.Add(new VegetationSourceDisposition("osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, VegetationSourceDispositionKind.OutsideAoi, "vegetation relation member lies outside canonical AOI after exact relation assembly"));
                else if (invalidRelationMemberWays.Contains(way.Id)) dispositions.Add(new VegetationSourceDisposition("osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, VegetationSourceDispositionKind.Invalid, "vegetation relation member belongs to an invalid, unclosed multipolygon"));
                else if (relationMemberWays.Contains(way.Id)) dispositions.Add(new VegetationSourceDisposition("osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, VegetationSourceDispositionKind.SkippedByPolicy, "vegetation relation member is accounted by relation-level canonicalization"));
                else if (candidate && !dispositions.Any(x => x.SourceIdentity == "osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture))) dispositions.Add(new VegetationSourceDisposition("osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, VegetationSourceDispositionKind.Invalid, "vegetation source way was not representable"));
                else if (!candidate) dispositions.Add(new VegetationSourceDisposition("osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, VegetationSourceDispositionKind.SkippedByPolicy, "no supported vegetation semantics"));
            }
            foreach (RawRelation relation in relations.Values.OrderBy(x => x.Id))
            {
                bool candidate = IsVegetationMultipolygon(relation.Tags, out _);
                VegetationSourceDispositionKind disposition = representedRelations.Contains(relation.Id) ? VegetationSourceDispositionKind.RepresentedPrimary : outsideRelations.Contains(relation.Id) ? VegetationSourceDispositionKind.OutsideAoi : candidate ? VegetationSourceDispositionKind.Invalid : VegetationSourceDispositionKind.SkippedByPolicy;
                string reason = representedRelations.Contains(relation.Id) ? "represented canonical OSM vegetation relation" : outsideRelations.Contains(relation.Id) ? "vegetation multipolygon lies outside canonical AOI after exact source-topology assembly" : invalidRelationReasons.TryGetValue(relation.Id, out string? invalidReason) ? invalidReason : candidate ? "vegetation multipolygon was not representable" : "no supported vegetation relation semantics";
                dispositions.Add(new VegetationSourceDisposition("osm:relation:" + relation.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector, disposition, reason));
            }
            HashSet<long> representedNodes = new HashSet<long>(representedWays.Where(ways.ContainsKey).SelectMany(id => ways[id].NodeIds));
            foreach (RawNode node in nodes.Values.OrderBy(x => x.Id))
            {
                bool represented = representedNodes.Contains(node.Id);
                dispositions.Add(new VegetationSourceDisposition("osm:node:" + node.Id.ToString(CultureInfo.InvariantCulture), VegetationSourceFamily.OsmVector,
                    represented ? VegetationSourceDispositionKind.RepresentedPrimary : VegetationSourceDispositionKind.SkippedByPolicy,
                    represented ? "source node referenced by represented canonical vegetation geometry" : "source node not referenced by represented vegetation geometry"));
            }
            return new VegetationModel(context, regions, dispositions);
        }

        private static VegetationSourceEvidence Evidence(IEnumerable<VegetationSourceReference> lineage, IReadOnlyDictionary<string, string> tags)
            => new VegetationSourceEvidence(VegetationSourceFamily.OsmVector, ProviderId, DatasetId, DatasetVersion, AuthorityRank, null, lineage, tags.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new VegetationTag(x.Key, x.Value)));

        private static VegetationRing? BuildRing(MapCoordinateContext context, Dictionary<long, RawNode> nodes, long relationId, int ordinal, VegetationRingRole role, RingAssembly assembly)
        {
            List<Wgs84Coordinate> source = assembly.NodeIds.Select(id => nodes.TryGetValue(id, out RawNode? n) ? n.Coordinate : throw new OsmVegetationParseException(OsmVegetationParseFailureKind.DanglingReference, "Vegetation ring references missing node " + id.ToString(CultureInfo.InvariantCulture) + ".")).ToList();
            IReadOnlyList<VegetationVertex> clipped = VegetationGeometry.ClipRingToAoi(context, source);
            if (clipped.Count == 0) return null;
            VegetationSourceReference[] refs = assembly.WayIds.Distinct().OrderBy(x => x).Select(x => new VegetationSourceReference(VegetationSourceFamily.OsmVector, "way", x.ToString(CultureInfo.InvariantCulture))).ToArray();
            return new VegetationRing("veg:ring:osm:relation:" + relationId.ToString(CultureInfo.InvariantCulture) + ":" + role.ToString().ToLowerInvariant() + ":" + ordinal.ToString("D6", CultureInfo.InvariantCulture), role, clipped, refs);
        }

        private static bool PointInside(VegetationRing ring, LocalCoordinate p)
        {
            bool inside = false;
            IReadOnlyList<VegetationVertex> v = ring.Vertices;
            for (int i = 0, j = v.Count - 1; i < v.Count; j = i++)
            {
                double xi = v[i].Local.X, zi = v[i].Local.Z, xj = v[j].Local.X, zj = v[j].Local.Z;
                if (((zi > p.Z) != (zj > p.Z)) && p.X < (xj - xi) * (p.Z - zi) / ((zj - zi) == 0d ? double.Epsilon : zj - zi) + xi) inside = !inside;
            }
            return inside;
        }

        private static bool IsVegetationMultipolygon(IReadOnlyDictionary<string, string> tags, out VegetationClass cls)
        {
            if (Get(tags, "type") == "multipolygon" && VegetationClassMapper.TryMapOsm(tags, out cls)) return true;
            cls = VegetationClass.Unknown; return false;
        }

        private static string Get(IReadOnlyDictionary<string, string> tags, string key) => tags.TryGetValue(key, out string? v) ? v : string.Empty;

        private static List<RingAssembly> AssembleRings(List<RawWay> members)
        {
            List<RingAssembly> result = new List<RingAssembly>();
            Dictionary<long, RawWay> remaining = members.ToDictionary(x => x.Id);
            while (remaining.Count > 0)
            {
                RawWay first = remaining.Values.OrderBy(x => x.Id).First(); remaining.Remove(first.Id);
                if (first.NodeIds.Count < 2) throw Broken(first.Id);
                List<long> ids = new List<long>(first.NodeIds); List<long> wayIds = new List<long> { first.Id };
                while (ids[ids.Count - 1] != ids[0])
                {
                    long end = ids[ids.Count - 1];
                    RawWay[] candidates = remaining.Values.Where(w => w.NodeIds.Count >= 2 && (w.NodeIds[0] == end || w.NodeIds[w.NodeIds.Count - 1] == end)).OrderBy(w => w.Id).ToArray();
                    if (candidates.Length == 0) throw Broken(first.Id);
                    RawWay next = candidates[0]; remaining.Remove(next.Id);
                    bool reverse = next.NodeIds[0] != end;
                    IEnumerable<long> sequence = reverse ? next.NodeIds.AsEnumerable().Reverse() : next.NodeIds;
                    ids.AddRange(sequence.Skip(1)); wayIds.Add(next.Id);
                    if (ids.Count > 5_000_000) throw Broken(first.Id);
                }
                result.Add(new RingAssembly(ids, wayIds));
            }
            return result;
        }

        private static OsmVegetationParseException Broken(long id) => new OsmVegetationParseException(OsmVegetationParseFailureKind.BrokenMultipolygon, "Unable to close vegetation multipolygon ring beginning with way " + id.ToString(CultureInfo.InvariantCulture) + " using exact source topology.");
        private static void EnsureNodes(Dictionary<long, RawNode> nodes, RawWay way) { foreach (long id in way.NodeIds) if (!nodes.ContainsKey(id)) throw new OsmVegetationParseException(OsmVegetationParseFailureKind.DanglingReference, "Vegetation way references missing node " + id.ToString(CultureInfo.InvariantCulture) + "."); }

        private static RawNode ReadNode(XmlReader r, System.Threading.CancellationToken token)
        {
            long id = Positive(r.GetAttribute("id"), "node id"); double lat = Number(r.GetAttribute("lat"), "node latitude"), lon = Number(r.GetAttribute("lon"), "node longitude");
            Wgs84Coordinate c; try { c = new Wgs84Coordinate(lat, lon); } catch (Exception ex) { throw new OsmVegetationParseException(OsmVegetationParseFailureKind.InvalidElement, "Invalid vegetation source coordinate.", ex); }
            return new RawNode(id, c, ReadTags(r, "node", token));
        }

        private static RawWay ReadWay(XmlReader r, System.Threading.CancellationToken token)
        {
            long id = Positive(r.GetAttribute("id"), "way id"); List<long> refs = new List<long>(); Dictionary<string, string> tags = new Dictionary<string, string>(StringComparer.Ordinal);
            if (r.IsEmptyElement) return new RawWay(id, refs, tags); int depth = r.Depth;
            while (r.Read()) { token.ThrowIfCancellationRequested(); if (r.NodeType == XmlNodeType.EndElement && r.Depth == depth && r.Name == "way") break; if (r.NodeType != XmlNodeType.Element) continue; if (r.Name == "nd") refs.Add(Positive(r.GetAttribute("ref"), "way node ref")); else if (r.Name == "tag") AddTag(tags, r.GetAttribute("k"), r.GetAttribute("v"), "way"); }
            return new RawWay(id, refs, tags);
        }

        private static RawRelation ReadRelation(XmlReader r, System.Threading.CancellationToken token)
        {
            long id = Positive(r.GetAttribute("id"), "relation id"); List<RawMember> members = new List<RawMember>(); Dictionary<string, string> tags = new Dictionary<string, string>(StringComparer.Ordinal);
            if (r.IsEmptyElement) return new RawRelation(id, members, tags); int depth = r.Depth;
            while (r.Read()) { token.ThrowIfCancellationRequested(); if (r.NodeType == XmlNodeType.EndElement && r.Depth == depth && r.Name == "relation") break; if (r.NodeType != XmlNodeType.Element) continue; if (r.Name == "member") members.Add(new RawMember(r.GetAttribute("type") ?? string.Empty, Positive(r.GetAttribute("ref"), "relation member ref"), r.GetAttribute("role") ?? string.Empty)); else if (r.Name == "tag") AddTag(tags, r.GetAttribute("k"), r.GetAttribute("v"), "relation"); }
            return new RawRelation(id, members, tags);
        }

        private static Dictionary<string, string> ReadTags(XmlReader r, string owner, System.Threading.CancellationToken token)
        {
            Dictionary<string, string> tags = new Dictionary<string, string>(StringComparer.Ordinal); if (r.IsEmptyElement) return tags; int depth = r.Depth;
            while (r.Read()) { token.ThrowIfCancellationRequested(); if (r.NodeType == XmlNodeType.EndElement && r.Depth == depth && r.Name == owner) break; if (r.NodeType == XmlNodeType.Element && r.Name == "tag") AddTag(tags, r.GetAttribute("k"), r.GetAttribute("v"), owner); }
            return tags;
        }

        private static void AddTag(Dictionary<string, string> tags, string? key, string? value, string owner)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new OsmVegetationParseException(OsmVegetationParseFailureKind.InvalidElement, "Missing OSM vegetation tag key on " + owner + ".");
            string k = key!, v = value ?? string.Empty;
            if (tags.TryGetValue(k, out string? existing) && !StringComparer.Ordinal.Equals(existing, v)) throw new OsmVegetationParseException(OsmVegetationParseFailureKind.InvalidElement, "Conflicting duplicate OSM vegetation tag on " + owner + ".");
            tags[k] = v;
        }

        private static long Positive(string? value, string field) { if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long x) || x <= 0) throw new OsmVegetationParseException(OsmVegetationParseFailureKind.InvalidElement, "Invalid positive " + field + "."); return x; }
        private static double Number(string? value, string field) { if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) || double.IsNaN(x) || double.IsInfinity(x)) throw new OsmVegetationParseException(OsmVegetationParseFailureKind.InvalidElement, "Invalid " + field + "."); return x; }
        private static void Add<T>(Dictionary<long, T> target, long id, T value, string kind) { if (target.ContainsKey(id)) throw new OsmVegetationParseException(OsmVegetationParseFailureKind.DuplicateSourceId, "Duplicate OSM " + kind + " ID " + id.ToString(CultureInfo.InvariantCulture) + "."); target.Add(id, value); }

        private sealed class RawNode { public RawNode(long id, Wgs84Coordinate coordinate, Dictionary<string, string> tags) { Id = id; Coordinate = coordinate; Tags = tags; } public long Id { get; } public Wgs84Coordinate Coordinate { get; } public Dictionary<string, string> Tags { get; } }
        private sealed class RawWay { public RawWay(long id, List<long> nodeIds, Dictionary<string, string> tags) { Id = id; NodeIds = nodeIds; Tags = tags; } public long Id { get; } public List<long> NodeIds { get; } public Dictionary<string, string> Tags { get; } }
        private sealed class RawRelation { public RawRelation(long id, List<RawMember> members, Dictionary<string, string> tags) { Id = id; Members = members; Tags = tags; } public long Id { get; } public List<RawMember> Members { get; } public Dictionary<string, string> Tags { get; } }
        private sealed class RawMember { public RawMember(string type, long reference, string role) { Type = type; Ref = reference; Role = role; } public string Type { get; } public long Ref { get; } public string Role { get; } }
        private sealed class RingAssembly { public RingAssembly(List<long> nodeIds, List<long> wayIds) { NodeIds = nodeIds; WayIds = wayIds; } public List<long> NodeIds { get; } public List<long> WayIds { get; } }
    }
}
