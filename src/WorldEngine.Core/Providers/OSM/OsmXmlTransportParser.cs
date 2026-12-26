using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Providers.OSM
{
    public enum OsmTransportParseFailureKind
    {
        InvalidXml,
        InvalidElement,
        DuplicateSourceId,
        DanglingReference,
        UnsupportedMemberType
    }

    public sealed class OsmTransportParseException : IOException
    {
        public OsmTransportParseException(OsmTransportParseFailureKind kind, string message) : base(message) { Kind = kind; }
        public OsmTransportParseException(OsmTransportParseFailureKind kind, string message, Exception inner) : base(message, inner) { Kind = kind; }
        public OsmTransportParseFailureKind Kind { get; }
    }

    /// <summary>
    /// Streaming OSM XML 0.6 parser. XML is read forward-only; the parser retains
    /// compact source records until transport/relation reachability can be resolved.
    /// It deliberately does not build a final topology graph or project coordinates.
    /// </summary>
    public sealed class OsmXmlTransportParser
    {
        public TransportDataset Parse(Stream stream, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (!stream.CanRead) throw new ArgumentException("OSM XML stream must be readable.", nameof(stream));

            Dictionary<long, RawNode> nodes = new Dictionary<long, RawNode>();
            Dictionary<long, RawWay> ways = new Dictionary<long, RawWay>();
            Dictionary<long, RawRelation> relations = new Dictionary<long, RawRelation>();

            bool sawOsmRoot = false;
            try
            {
                XmlReaderSettings settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreComments = true,
                    IgnoreProcessingInstructions = true,
                    IgnoreWhitespace = true,
                    CloseInput = false
                };
                using (XmlReader reader = XmlReader.Create(stream, settings))
                {
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (reader.NodeType != XmlNodeType.Element) continue;
                        if (reader.Name == "osm")
                        {
                            if (reader.Depth != 0 || sawOsmRoot)
                                throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OSM XML must contain exactly one top-level osm element.");
                            sawOsmRoot = true;
                            string? version = reader.GetAttribute("version");
                            if (!StringComparer.Ordinal.Equals(version, "0.6"))
                                throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OSM XML root must declare version 0.6.");
                        }
                        else if (reader.Depth == 1 && reader.Name == "remark")
                            throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OpenStreetMap returned an incomplete road download.");
                        else if (reader.Name == "node")
                        {
                            RawNode node = ReadNode(reader, cancellationToken);
                            AddUnique(nodes, node.Id, node, x => x.Canonical(), "node");
                        }
                        else if (reader.Name == "way")
                        {
                            RawWay way = ReadWay(reader, cancellationToken);
                            AddUnique(ways, way.Id, way, x => x.Canonical(), "way");
                        }
                        else if (reader.Name == "relation")
                        {
                            RawRelation relation = ReadRelation(reader, cancellationToken);
                            AddUnique(relations, relation.Id, relation, x => x.Canonical(), "relation");
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (OsmTransportParseException) { throw; }
            catch (XmlException ex)
            {
                throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidXml, "Malformed OSM XML.", ex);
            }
            catch (FormatException ex)
            {
                throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OSM XML contains an invalid numeric value.", ex);
            }
            catch (OverflowException ex)
            {
                throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OSM XML contains an out-of-range numeric value.", ex);
            }

            if (!sawOsmRoot)
                throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OSM XML root element is missing.");

            return BuildDataset(nodes, ways, relations, cancellationToken);
        }

        private static TransportDataset BuildDataset(
            Dictionary<long, RawNode> rawNodes,
            Dictionary<long, RawWay> rawWays,
            Dictionary<long, RawRelation> rawRelations,
            CancellationToken cancellationToken)
        {
            HashSet<long> representedRelationIds = new HashSet<long>(rawRelations.Values
                .Where(x => IsTransportRelation(x.Tags) && HasLocallyResolvableCriticalMembers(x, rawWays, rawNodes))
                .Select(x => x.Id));
            bool changed;
            do
            {
                changed = false;
                foreach (long relationId in representedRelationIds.ToArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!rawRelations.TryGetValue(relationId, out RawRelation? relation)) continue;
                    foreach (RawMember member in relation.Members)
                    {
                        if (member.Type == TransportRelationMemberType.Relation
                            && rawRelations.TryGetValue(member.Reference, out RawRelation? nested)
                            && IsTransportRelation(nested.Tags)
                            && HasLocallyResolvableCriticalMembers(nested, rawWays, rawNodes)
                            && representedRelationIds.Add(member.Reference)) changed = true;
                    }
                }
            } while (changed);

            HashSet<long> representedWayIds = new HashSet<long>(rawWays.Values.Where(x => IsTransportWay(x.Tags)).Select(x => x.Id));
            HashSet<long> representedNodeIds = new HashSet<long>(rawNodes.Values.Where(x => IsTransportNode(x.Tags)).Select(x => x.Id));

            foreach (long relationId in representedRelationIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RawRelation relation = rawRelations[relationId];
                foreach (RawMember member in relation.Members)
                {
                    if (member.Type == TransportRelationMemberType.Way
                        && rawWays.TryGetValue(member.Reference, out RawWay? memberWay)
                        && IsTransportWay(memberWay.Tags)) representedWayIds.Add(member.Reference);
                    else if (member.Type == TransportRelationMemberType.Node && rawNodes.ContainsKey(member.Reference)) representedNodeIds.Add(member.Reference);
                }
            }

            foreach (long wayId in representedWayIds.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!rawWays.TryGetValue(wayId, out RawWay? way))
                    throw new OsmTransportParseException(OsmTransportParseFailureKind.DanglingReference, "Represented transport relation references missing way " + wayId.ToString(CultureInfo.InvariantCulture) + ".");
                if (way.NodeIds.Count < 2)
                    throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "Transport way " + wayId.ToString(CultureInfo.InvariantCulture) + " contains fewer than two node references.");
                foreach (long nodeId in way.NodeIds) representedNodeIds.Add(nodeId);
            }

            foreach (long nodeId in representedNodeIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!rawNodes.ContainsKey(nodeId))
                    throw new OsmTransportParseException(OsmTransportParseFailureKind.DanglingReference, "Represented transport feature references missing node " + nodeId.ToString(CultureInfo.InvariantCulture) + ".");
            }

            // Relation members may point outside the downloaded AOI (especially
            // long route relations). Their ordered source IDs and roles remain part
            // of the canonical relation even when the member geometry is external.
            // Represented ways remain strict about node references because those
            // nodes are required to reconstruct exact source geometry.

            TransportNode[] nodes = representedNodeIds.OrderBy(x => x).Select(id => rawNodes[id].ToCanonical()).ToArray();
            TransportWay[] ways = representedWayIds.OrderBy(x => x).Select(id => rawWays[id].ToCanonical()).ToArray();
            TransportRelation[] relations = representedRelationIds.OrderBy(x => x).Select(id => rawRelations[id].ToCanonical()).ToArray();

            List<TransportSourceDisposition> dispositions = new List<TransportSourceDisposition>(rawNodes.Count + rawWays.Count + rawRelations.Count);
            foreach (RawNode node in rawNodes.Values.OrderBy(x => x.Id))
                dispositions.Add(new TransportSourceDisposition(TransportSourceElementType.Node, node.Id,
                    representedNodeIds.Contains(node.Id) ? TransportSourceDispositionKind.Represented : TransportSourceDispositionKind.SkippedByPolicy,
                    representedNodeIds.Contains(node.Id) ? "represented-canonical-transport-node" : "dependency-node-not-referenced-by-represented-transport"));
            foreach (RawWay way in rawWays.Values.OrderBy(x => x.Id))
                dispositions.Add(new TransportSourceDisposition(TransportSourceElementType.Way, way.Id,
                    representedWayIds.Contains(way.Id) ? TransportSourceDispositionKind.Represented : TransportSourceDispositionKind.SkippedByPolicy,
                    representedWayIds.Contains(way.Id) ? "represented-canonical-transport-way"
                        : IsExplicitArea(way.Tags) && way.Tags.ContainsKey("highway")
                            ? "non-linear-highway-area"
                            : "no-supported-transport-semantics-or-relation-membership"));
            foreach (RawRelation relation in rawRelations.Values.OrderBy(x => x.Id))
                dispositions.Add(new TransportSourceDisposition(TransportSourceElementType.Relation, relation.Id,
                    representedRelationIds.Contains(relation.Id) ? TransportSourceDispositionKind.Represented : TransportSourceDispositionKind.SkippedByPolicy,
                    representedRelationIds.Contains(relation.Id) ? "represented-canonical-transport-relation"
                        : IsRestrictionRelation(relation.Tags) && !HasLocallyResolvableCriticalMembers(relation, rawWays, rawNodes)
                            ? "incomplete-critical-restriction-membership-outside-acquired-aoi"
                            : "no-supported-transport-relation-semantics"));

            try { return new TransportDataset(nodes, ways, relations, dispositions); }
            catch (InvalidOperationException ex)
            {
                throw new OsmTransportParseException(OsmTransportParseFailureKind.DanglingReference, ex.Message, ex);
            }
        }

        private static RawNode ReadNode(XmlReader reader, CancellationToken cancellationToken)
        {
            long id = PositiveLong(reader.GetAttribute("id"), "node id");
            double latitude = FiniteDouble(reader.GetAttribute("lat"), "node latitude");
            double longitude = FiniteDouble(reader.GetAttribute("lon"), "node longitude");
            Wgs84Coordinate coordinate;
            try { coordinate = new Wgs84Coordinate(latitude, longitude); }
            catch (ArgumentOutOfRangeException ex) { throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OSM node coordinate is outside WGS84 bounds for node " + id.ToString(CultureInfo.InvariantCulture) + ".", ex); }
            Dictionary<string, string> tags = ReadTagsOnly(reader, "node", cancellationToken);
            return new RawNode(id, coordinate, tags);
        }

        private static RawWay ReadWay(XmlReader reader, CancellationToken cancellationToken)
        {
            long id = PositiveLong(reader.GetAttribute("id"), "way id");
            List<long> refs = new List<long>();
            Dictionary<string, string> tags = new Dictionary<string, string>(StringComparer.Ordinal);
            if (reader.IsEmptyElement) return new RawWay(id, refs, tags);
            int depth = reader.Depth;
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth && reader.Name == "way") break;
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.Name == "nd") refs.Add(PositiveLong(reader.GetAttribute("ref"), "way node ref"));
                else if (reader.Name == "tag") AddTag(tags, reader.GetAttribute("k"), reader.GetAttribute("v"), "way " + id.ToString(CultureInfo.InvariantCulture));
            }
            return new RawWay(id, refs, tags);
        }

        private static RawRelation ReadRelation(XmlReader reader, CancellationToken cancellationToken)
        {
            long id = PositiveLong(reader.GetAttribute("id"), "relation id");
            List<RawMember> members = new List<RawMember>();
            Dictionary<string, string> tags = new Dictionary<string, string>(StringComparer.Ordinal);
            if (reader.IsEmptyElement) return new RawRelation(id, members, tags);
            int depth = reader.Depth;
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth && reader.Name == "relation") break;
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.Name == "member")
                {
                    string? type = reader.GetAttribute("type");
                    TransportRelationMemberType memberType;
                    if (StringComparer.Ordinal.Equals(type, "node")) memberType = TransportRelationMemberType.Node;
                    else if (StringComparer.Ordinal.Equals(type, "way")) memberType = TransportRelationMemberType.Way;
                    else if (StringComparer.Ordinal.Equals(type, "relation")) memberType = TransportRelationMemberType.Relation;
                    else throw new OsmTransportParseException(OsmTransportParseFailureKind.UnsupportedMemberType, "Unsupported OSM relation member type: " + (type ?? "<null>") + ".");
                    members.Add(new RawMember(memberType, PositiveLong(reader.GetAttribute("ref"), "relation member ref"), reader.GetAttribute("role") ?? string.Empty));
                }
                else if (reader.Name == "tag") AddTag(tags, reader.GetAttribute("k"), reader.GetAttribute("v"), "relation " + id.ToString(CultureInfo.InvariantCulture));
            }
            return new RawRelation(id, members, tags);
        }

        private static Dictionary<string, string> ReadTagsOnly(XmlReader reader, string elementName, CancellationToken cancellationToken)
        {
            Dictionary<string, string> tags = new Dictionary<string, string>(StringComparer.Ordinal);
            if (reader.IsEmptyElement) return tags;
            int depth = reader.Depth;
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth && reader.Name == elementName) break;
                if (reader.NodeType == XmlNodeType.Element && reader.Name == "tag") AddTag(tags, reader.GetAttribute("k"), reader.GetAttribute("v"), elementName);
            }
            return tags;
        }

        private static void AddTag(Dictionary<string, string> tags, string? key, string? value, string owner)
        {
            if (key is null) throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OSM tag key is missing on " + owner + ".");
            if (string.IsNullOrWhiteSpace(key)) throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "OSM tag key is missing on " + owner + ".");
            string canonicalKey = key;
            string canonicalValue = value ?? string.Empty;
            if (tags.TryGetValue(canonicalKey, out string? existing))
            {
                if (!StringComparer.Ordinal.Equals(existing, canonicalValue)) throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "Conflicting duplicate OSM tag '" + canonicalKey + "' on " + owner + ".");
                return;
            }
            tags.Add(canonicalKey, canonicalValue);
        }

        private static bool IsTransportNode(IReadOnlyDictionary<string, string> tags)
        {
            return tags.ContainsKey("highway") || tags.ContainsKey("railway") || tags.ContainsKey("public_transport");
        }

        private static bool IsTransportWay(IReadOnlyDictionary<string, string> tags)
        {
            // OSM uses highway=* on both linear networks and polygonal plazas.
            // An explicit area=yes way is land-cover/area geometry, not a road
            // centerline. Feeding its closed ring into transport topology creates
            // false junctions where a true path touches or crosses the plaza.
            if (IsExplicitArea(tags)) return false;
            if (tags.ContainsKey("highway")) return true;
            if (tags.TryGetValue("railway", out string? railway)
                && (StringComparer.OrdinalIgnoreCase.Equals(railway, "rail")
                    || StringComparer.OrdinalIgnoreCase.Equals(railway, "narrow_gauge")
                    || StringComparer.OrdinalIgnoreCase.Equals(railway, "light_rail")
                    || StringComparer.OrdinalIgnoreCase.Equals(railway, "subway")
                    || StringComparer.OrdinalIgnoreCase.Equals(railway, "tram"))) return true;
            return tags.TryGetValue("route", out string? route) && StringComparer.OrdinalIgnoreCase.Equals(route, "ferry");
        }

        private static bool IsExplicitArea(IReadOnlyDictionary<string, string> tags)
        {
            if (!tags.TryGetValue("area", out string? area)) return false;
            return StringComparer.OrdinalIgnoreCase.Equals(area, "yes")
                || StringComparer.OrdinalIgnoreCase.Equals(area, "true")
                || StringComparer.Ordinal.Equals(area, "1");
        }

        private static bool IsTransportRelation(IReadOnlyDictionary<string, string> tags)
        {
            tags.TryGetValue("type", out string? type);
            if (StringComparer.OrdinalIgnoreCase.Equals(type, "restriction")
                || StringComparer.OrdinalIgnoreCase.Equals(type, "route")
                || StringComparer.OrdinalIgnoreCase.Equals(type, "route_master")
                || StringComparer.OrdinalIgnoreCase.Equals(type, "public_transport")) return true;
            return tags.ContainsKey("restriction") || tags.ContainsKey("route");
        }

        private static bool IsRestrictionRelation(IReadOnlyDictionary<string, string> tags)
        {
            tags.TryGetValue("type", out string? type);
            return StringComparer.OrdinalIgnoreCase.Equals(type, "restriction")
                || tags.ContainsKey("restriction")
                || tags.Keys.Any(x => x.StartsWith("restriction:", StringComparison.Ordinal));
        }

        private static bool HasLocallyResolvableCriticalMembers(
            RawRelation relation,
            IReadOnlyDictionary<long, RawWay> ways,
            IReadOnlyDictionary<long, RawNode> nodes)
        {
            if (!IsRestrictionRelation(relation.Tags)) return true;
            foreach (RawMember member in relation.Members)
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(member.Role, "from")
                    && !StringComparer.OrdinalIgnoreCase.Equals(member.Role, "to")
                    && !StringComparer.OrdinalIgnoreCase.Equals(member.Role, "via")) continue;
                if (member.Type == TransportRelationMemberType.Node && !nodes.ContainsKey(member.Reference)) return false;
                if (member.Type == TransportRelationMemberType.Way
                    && (!ways.TryGetValue(member.Reference, out RawWay? way) || !IsTransportWay(way.Tags))) return false;
            }
            return true;
        }

        private static long PositiveLong(string? value, string label)
        {
            if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long result) || result <= 0)
                throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "Invalid positive OSM " + label + ": " + (value ?? "<null>") + ".");
            return result;
        }

        private static double FiniteDouble(string? value, string label)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) || double.IsNaN(result) || double.IsInfinity(result))
                throw new OsmTransportParseException(OsmTransportParseFailureKind.InvalidElement, "Invalid finite OSM " + label + ": " + (value ?? "<null>") + ".");
            return result;
        }

        private static void AddUnique<T>(Dictionary<long, T> target, long id, T value, Func<T, string> canonical, string label) where T : class
        {
            // Duplicate records are rare, so avoid nullable-flow ambiguity from the
            // netstandard2.0 TryGetValue annotations and pay the second lookup only
            // on the duplicate path. Identical duplicates are idempotent; conflicting
            // source identities fail closed.
            if (!target.ContainsKey(id))
            {
                target.Add(id, value);
                return;
            }

            T existing = target[id];
            if (!StringComparer.Ordinal.Equals(canonical(existing), canonical(value)))
                throw new OsmTransportParseException(OsmTransportParseFailureKind.DuplicateSourceId, "Conflicting duplicate OSM " + label + " ID " + id.ToString(CultureInfo.InvariantCulture) + ".");
        }

        private static IReadOnlyList<TransportTag> Tags(IReadOnlyDictionary<string, string> tags)
        {
            return tags.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new TransportTag(x.Key, x.Value)).ToArray();
        }

        private sealed class RawNode
        {
            public RawNode(long id, Wgs84Coordinate coordinate, IReadOnlyDictionary<string, string> tags) { Id = id; Coordinate = coordinate; Tags = tags; }
            public long Id { get; }
            public Wgs84Coordinate Coordinate { get; }
            public IReadOnlyDictionary<string, string> Tags { get; }
            public TransportNode ToCanonical() => new TransportNode(Id, Coordinate, OsmXmlTransportParser.Tags(Tags));
            public string Canonical() => ToCanonical().CanonicalMetadataForProvider();
        }

        private sealed class RawWay
        {
            public RawWay(long id, IReadOnlyList<long> nodeIds, IReadOnlyDictionary<string, string> tags) { Id = id; NodeIds = nodeIds; Tags = tags; }
            public long Id { get; }
            public IReadOnlyList<long> NodeIds { get; }
            public IReadOnlyDictionary<string, string> Tags { get; }
            public TransportWay ToCanonical() => new TransportWay(Id, NodeIds, OsmXmlTransportParser.Tags(Tags));
            public string Canonical() => Id.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(",", NodeIds.Select(x => x.ToString(CultureInfo.InvariantCulture))) + "|" + TagText(Tags);
        }

        private sealed class RawRelation
        {
            public RawRelation(long id, IReadOnlyList<RawMember> members, IReadOnlyDictionary<string, string> tags) { Id = id; Members = members; Tags = tags; }
            public long Id { get; }
            public IReadOnlyList<RawMember> Members { get; }
            public IReadOnlyDictionary<string, string> Tags { get; }
            public TransportRelation ToCanonical() => new TransportRelation(Id, Members.Select(x => new TransportRelationMember(x.Type, x.Reference, x.Role)), OsmXmlTransportParser.Tags(Tags));
            public string Canonical() => Id.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(";", Members.Select(x => ((int)x.Type).ToString(CultureInfo.InvariantCulture) + ":" + x.Reference.ToString(CultureInfo.InvariantCulture) + ":" + x.Role)) + "|" + TagText(Tags);
        }

        private sealed class RawMember
        {
            public RawMember(TransportRelationMemberType type, long reference, string role) { Type = type; Reference = reference; Role = role; }
            public TransportRelationMemberType Type { get; }
            public long Reference { get; }
            public string Role { get; }
        }

        private static string TagText(IReadOnlyDictionary<string, string> tags) => string.Join(";", tags.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + x.Value));
    }

    internal static class TransportProviderCanonicalExtensions
    {
        public static string CanonicalMetadataForProvider(this TransportNode node)
        {
            return node.OsmNodeId.ToString(CultureInfo.InvariantCulture) + "|" + node.Coordinate.ToString() + "|" + string.Join(";", node.Tags.Select(x => x.Key + "=" + x.Value));
        }
    }
}
