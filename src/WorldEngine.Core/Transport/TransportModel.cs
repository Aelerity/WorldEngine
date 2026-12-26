using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using WorldEngine.Core.Geodesy;

namespace WorldEngine.Core.Transport
{
    public enum TransportOnewayDirection
    {
        Unspecified = 0,
        Bidirectional = 1,
        Forward = 2,
        Reverse = 3
    }

    [Flags]
    public enum TransportModeClass
    {
        None = 0,
        MotorRoad = 1 << 0,
        Path = 1 << 1,
        Bicycle = 1 << 2,
        Pedestrian = 1 << 3,
        Rail = 1 << 4,
        Tram = 1 << 5,
        LightRail = 1 << 6,
        Ferry = 1 << 7
    }

    public enum TransportRelationMemberType
    {
        Node = 0,
        Way = 1,
        Relation = 2
    }

    public enum TransportSourceElementType
    {
        Node = 0,
        Way = 1,
        Relation = 2
    }

    public enum TransportSourceDispositionKind
    {
        Represented = 0,
        SkippedByPolicy = 1
    }

    public sealed class TransportTag : IEquatable<TransportTag>
    {
        public TransportTag(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("OSM tag key is required.", nameof(key));
            Key = key;
            Value = value ?? string.Empty;
        }

        public string Key { get; }
        public string Value { get; }

        public bool Equals(TransportTag? other)
        {
            return other != null
                && StringComparer.Ordinal.Equals(Key, other.Key)
                && StringComparer.Ordinal.Equals(Value, other.Value);
        }

        public override bool Equals(object? obj) => Equals(obj as TransportTag);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Key);
        public override string ToString() => Key + "=" + Value;
    }

    public sealed class TransportSourceIdentity : IEquatable<TransportSourceIdentity>
    {
        public TransportSourceIdentity(string providerId, TransportSourceElementType elementType, long sourceId)
        {
            if (string.IsNullOrWhiteSpace(providerId)) throw new ArgumentException("Provider ID is required.", nameof(providerId));
            if (sourceId <= 0) throw new ArgumentOutOfRangeException(nameof(sourceId), "Source ID must be positive.");
            ProviderId = providerId.Trim().ToLowerInvariant();
            ElementType = elementType;
            SourceId = sourceId;
        }

        public string ProviderId { get; }
        public TransportSourceElementType ElementType { get; }
        public long SourceId { get; }
        public string StableId => ProviderId + ":" + ElementType.ToString().ToLowerInvariant() + ":" + SourceId.ToString(CultureInfo.InvariantCulture);

        public bool Equals(TransportSourceIdentity? other)
        {
            return other != null
                && StringComparer.Ordinal.Equals(ProviderId, other.ProviderId)
                && ElementType == other.ElementType
                && SourceId == other.SourceId;
        }

        public override bool Equals(object? obj) => Equals(obj as TransportSourceIdentity);
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = StringComparer.Ordinal.GetHashCode(ProviderId);
                hash = (hash * 397) ^ (int)ElementType;
                hash = (hash * 397) ^ SourceId.GetHashCode();
                return hash;
            }
        }
    }

    public sealed class StreetIdentity
    {
        public StreetIdentity(
            string? primaryName,
            string? officialName,
            string? alternateName,
            string? reference,
            long sourceWayId,
            IEnumerable<string>? routeReferences = null,
            IEnumerable<long>? sourceWayIds = null)
        {
            if (sourceWayId <= 0) throw new ArgumentOutOfRangeException(nameof(sourceWayId));
            PrimaryName = primaryName ?? string.Empty;
            OfficialName = officialName ?? string.Empty;
            AlternateName = alternateName ?? string.Empty;
            Reference = reference ?? string.Empty;
            SourceWayId = sourceWayId;
            RouteReferences = Array.AsReadOnly((routeReferences ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray());
            long[] ids = (sourceWayIds ?? Array.Empty<long>()).Concat(new[] { sourceWayId }).Distinct().OrderBy(x => x).ToArray();
            if (ids.Length == 0 || ids.Any(x => x <= 0)) throw new ArgumentException("Street identity source way IDs must be positive.", nameof(sourceWayIds));
            SourceWayIds = Array.AsReadOnly(ids);
        }

        public string PrimaryName { get; }
        public string OfficialName { get; }
        public string AlternateName { get; }
        public string Reference { get; }
        public long SourceWayId { get; }
        public IReadOnlyList<string> RouteReferences { get; }
        public IReadOnlyList<long> SourceWayIds { get; }
    }

    public sealed class TransportWaySemantics
    {
        public TransportWaySemantics(IReadOnlyList<TransportTag> tags, long sourceWayId)
        {
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            SourceWayId = sourceWayId;
            Highway = Value(tags, "highway");
            Railway = Value(tags, "railway");
            Route = Value(tags, "route");
            Lanes = PositiveInt(Value(tags, "lanes"));
            LanesForward = PositiveInt(Value(tags, "lanes:forward"));
            LanesBackward = PositiveInt(Value(tags, "lanes:backward"));
            LanesBothWays = NonNegativeInt(Value(tags, "lanes:both_ways"));
            OnewayRaw = Value(tags, "oneway");
            Oneway = ParseOneway(OnewayRaw, Value(tags, "junction"));
            MaxSpeed = Value(tags, "maxspeed");
            Bridge = Value(tags, "bridge");
            Tunnel = Value(tags, "tunnel");
            LayerRaw = Value(tags, "layer");
            Layer = SignedLayer(LayerRaw);
            Level = Value(tags, "level");
            Covered = Value(tags, "covered");
            Ford = Value(tags, "ford");
            Width = Value(tags, "width");
            Shoulder = Value(tags, "shoulder");
            Surface = Value(tags, "surface");
            Sidewalk = Value(tags, "sidewalk");
            Cycleway = Value(tags, "cycleway");
            CyclewayLeft = Value(tags, "cycleway:left");
            CyclewayRight = Value(tags, "cycleway:right");
            CyclewayBoth = Value(tags, "cycleway:both");
            ParkingLaneLeft = FirstNonEmpty(Value(tags, "parking:lane:left"), Value(tags, "parking:left"));
            ParkingLaneRight = FirstNonEmpty(Value(tags, "parking:lane:right"), Value(tags, "parking:right"));
            ParkingLaneBoth = FirstNonEmpty(Value(tags, "parking:lane:both"), Value(tags, "parking:both"));
            Median = FirstNonEmpty(Value(tags, "median"), Value(tags, "divider"));
            Access = Value(tags, "access");
            Vehicle = Value(tags, "vehicle");
            MotorVehicle = Value(tags, "motor_vehicle");
            Service = Value(tags, "service");
            Junction = Value(tags, "junction");
            Name = Value(tags, "name");
            OfficialName = Value(tags, "official_name");
            AlternateName = Value(tags, "alt_name");
            Reference = Value(tags, "ref");
            Modes = ClassifyModes(tags, Highway, Railway, Route);
            StreetIdentity = new StreetIdentity(Name, OfficialName, AlternateName, Reference, sourceWayId);
        }

        public long SourceWayId { get; }
        public string Highway { get; }
        public string Railway { get; }
        public string Route { get; }
        public int? Lanes { get; }
        public int? LanesForward { get; }
        public int? LanesBackward { get; }
        public int? LanesBothWays { get; }
        public TransportOnewayDirection Oneway { get; }
        public string OnewayRaw { get; }
        public string MaxSpeed { get; }
        public string Bridge { get; }
        public string Tunnel { get; }
        public int? Layer { get; }
        public string LayerRaw { get; }
        public string Level { get; }
        public string Covered { get; }
        public string Ford { get; }
        public string Width { get; }
        public string Shoulder { get; }
        public string Surface { get; }
        public string Sidewalk { get; }
        public string Cycleway { get; }
        public string CyclewayLeft { get; }
        public string CyclewayRight { get; }
        public string CyclewayBoth { get; }
        public string ParkingLaneLeft { get; }
        public string ParkingLaneRight { get; }
        public string ParkingLaneBoth { get; }
        public string Median { get; }
        public string Access { get; }
        public string Vehicle { get; }
        public string MotorVehicle { get; }
        public string Service { get; }
        public string Junction { get; }
        public string Name { get; }
        public string OfficialName { get; }
        public string AlternateName { get; }
        public string Reference { get; }
        public TransportModeClass Modes { get; }
        public StreetIdentity StreetIdentity { get; }
        public bool IsBridge => FeatureTagEnabled(Bridge);
        public bool IsTunnel => FeatureTagEnabled(Tunnel);
        public bool IsRoundabout => StringComparer.OrdinalIgnoreCase.Equals(Junction, "roundabout");

        private static string Value(IReadOnlyList<TransportTag> tags, string key)
        {
            for (int i = 0; i < tags.Count; i++)
            {
                if (StringComparer.Ordinal.Equals(tags[i].Key, key)) return tags[i].Value;
            }
            return string.Empty;
        }

        private static string FirstNonEmpty(string first, string second) => first.Length != 0 ? first : second;

        private static int? PositiveInt(string value)
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) && result > 0) return result;
            return null;
        }

        private static int? NonNegativeInt(string value)
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) && result >= 0) return result;
            return null;
        }

        private static int? SignedLayer(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string normalized = value.Trim()
                .Replace('\u2212', '-')
                .Replace('\u2012', '-')
                .Replace('\u2013', '-')
                .Replace('\u2014', '-')
                .Replace('\uFE63', '-')
                .Replace('\uFF0D', '-');
            if (int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)) return result;
            if (double.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double fractional)
                && !double.IsNaN(fractional)
                && !double.IsInfinity(fractional)
                && fractional >= int.MinValue
                && fractional <= int.MaxValue)
            {
                if (fractional == 0d) return 0;
                double rounded = Math.Round(fractional, MidpointRounding.AwayFromZero);
                if (rounded == 0d) rounded = fractional < 0d ? -1d : 1d;
                return checked((int)rounded);
            }
            return null;
        }

        private static TransportOnewayDirection ParseOneway(string raw, string junction)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(raw, "-1")) return TransportOnewayDirection.Reverse;
            if (StringComparer.OrdinalIgnoreCase.Equals(raw, "yes")
                || StringComparer.OrdinalIgnoreCase.Equals(raw, "true")
                || StringComparer.OrdinalIgnoreCase.Equals(raw, "1")) return TransportOnewayDirection.Forward;
            if (StringComparer.OrdinalIgnoreCase.Equals(raw, "no")
                || StringComparer.OrdinalIgnoreCase.Equals(raw, "false")
                || StringComparer.OrdinalIgnoreCase.Equals(raw, "0")) return TransportOnewayDirection.Bidirectional;
            if (string.IsNullOrEmpty(raw) && StringComparer.OrdinalIgnoreCase.Equals(junction, "roundabout")) return TransportOnewayDirection.Forward;
            return TransportOnewayDirection.Unspecified;
        }

        private static TransportModeClass ClassifyModes(IReadOnlyList<TransportTag> tags, string highway, string railway, string route)
        {
            TransportModeClass result = TransportModeClass.None;
            if (!string.IsNullOrEmpty(highway))
            {
                switch (highway)
                {
                    case "footway":
                    case "pedestrian":
                    case "steps":
                        result |= TransportModeClass.Path | TransportModeClass.Pedestrian;
                        break;
                    case "cycleway":
                        result |= TransportModeClass.Path | TransportModeClass.Bicycle;
                        break;
                    case "path":
                    case "bridleway":
                        result |= TransportModeClass.Path;
                        break;
                    default:
                        result |= TransportModeClass.MotorRoad;
                        break;
                }
            }
            if (StringComparer.OrdinalIgnoreCase.Equals(railway, "tram")) result |= TransportModeClass.Tram;
            else if (StringComparer.OrdinalIgnoreCase.Equals(railway, "light_rail")) result |= TransportModeClass.Rail | TransportModeClass.LightRail;
            else if (!string.IsNullOrEmpty(railway) && !StringComparer.OrdinalIgnoreCase.Equals(railway, "abandoned") && !StringComparer.OrdinalIgnoreCase.Equals(railway, "disused")) result |= TransportModeClass.Rail;
            if (StringComparer.OrdinalIgnoreCase.Equals(route, "ferry")) result |= TransportModeClass.Ferry;
            string bicycle = Value(tags, "bicycle");
            if (Truthy(bicycle) || !string.IsNullOrEmpty(Value(tags, "cycleway")) || !string.IsNullOrEmpty(Value(tags, "cycleway:left")) || !string.IsNullOrEmpty(Value(tags, "cycleway:right")) || !string.IsNullOrEmpty(Value(tags, "cycleway:both"))) result |= TransportModeClass.Bicycle;
            string foot = Value(tags, "foot");
            if (Truthy(foot) || StringComparer.OrdinalIgnoreCase.Equals(highway, "path")) result |= TransportModeClass.Pedestrian;
            return result;
        }

        private static bool FeatureTagEnabled(string value)
        {
            // OSM bridge/tunnel values may name the structure type (for example
            // bridge=viaduct or tunnel=building_passage), so any explicit value
            // other than the conventional false forms is affirmative. The exact
            // source value remains in Bridge/Tunnel and the canonical tag bag.
            return !string.IsNullOrEmpty(value)
                && !StringComparer.OrdinalIgnoreCase.Equals(value, "no")
                && !StringComparer.OrdinalIgnoreCase.Equals(value, "false")
                && !StringComparer.OrdinalIgnoreCase.Equals(value, "0");
        }

        private static bool Truthy(string value)
        {
            return StringComparer.OrdinalIgnoreCase.Equals(value, "yes")
                || StringComparer.OrdinalIgnoreCase.Equals(value, "true")
                || StringComparer.OrdinalIgnoreCase.Equals(value, "1")
                || StringComparer.OrdinalIgnoreCase.Equals(value, "designated")
                || StringComparer.OrdinalIgnoreCase.Equals(value, "permissive");
        }
    }

    public sealed class TransportRelationMember
    {
        public TransportRelationMember(TransportRelationMemberType memberType, long reference, string? role)
        {
            if (reference <= 0) throw new ArgumentOutOfRangeException(nameof(reference), "OSM relation member reference must be positive.");
            MemberType = memberType;
            Reference = reference;
            Role = role ?? string.Empty;
        }

        public TransportRelationMemberType MemberType { get; }
        public long Reference { get; }
        public string Role { get; }
    }

    public sealed class TransportRelationSemantics
    {
        public TransportRelationSemantics(IReadOnlyList<TransportTag> tags)
        {
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            Type = Value(tags, "type");
            Restriction = Value(tags, "restriction");
            Route = Value(tags, "route");
            RouteMaster = Value(tags, "route_master");
            PublicTransport = Value(tags, "public_transport");
            Name = Value(tags, "name");
            Reference = Value(tags, "ref");
            Network = Value(tags, "network");
        }

        public string Type { get; }
        public string Restriction { get; }
        public string Route { get; }
        public string RouteMaster { get; }
        public string PublicTransport { get; }
        public string Name { get; }
        public string Reference { get; }
        public string Network { get; }
        public bool IsRestriction => StringComparer.OrdinalIgnoreCase.Equals(Type, "restriction") || Restriction.Length != 0;
        public bool IsRoute => StringComparer.OrdinalIgnoreCase.Equals(Type, "route")
            || StringComparer.OrdinalIgnoreCase.Equals(Type, "route_master")
            || Route.Length != 0
            || RouteMaster.Length != 0;

        private static string Value(IReadOnlyList<TransportTag> tags, string key)
        {
            for (int i = 0; i < tags.Count; i++) if (StringComparer.Ordinal.Equals(tags[i].Key, key)) return tags[i].Value;
            return string.Empty;
        }
    }

    public sealed class TransportNode
    {
        private readonly TransportTag[] _tags;

        public TransportNode(long osmNodeId, Wgs84Coordinate coordinate, IEnumerable<TransportTag>? tags = null)
        {
            SourceIdentity = new TransportSourceIdentity("openstreetmap", TransportSourceElementType.Node, osmNodeId);
            OsmNodeId = osmNodeId;
            Coordinate = coordinate;
            _tags = NormalizeTags(tags);
            Tags = Array.AsReadOnly(_tags);
        }

        public long OsmNodeId { get; }
        public TransportSourceIdentity SourceIdentity { get; }
        public Wgs84Coordinate Coordinate { get; }
        public IReadOnlyList<TransportTag> Tags { get; }
        internal string CanonicalMetadata() => "node|" + OsmNodeId.ToString(CultureInfo.InvariantCulture) + "|" + Coordinate.ToString() + "|" + TagsCanonical(_tags);

        internal static TransportTag[] NormalizeTags(IEnumerable<TransportTag>? tags)
        {
            TransportTag[] ordered = (tags ?? Array.Empty<TransportTag>())
                .OrderBy(x => x.Key, StringComparer.Ordinal)
                .ThenBy(x => x.Value, StringComparer.Ordinal)
                .ToArray();
            for (int i = 1; i < ordered.Length; i++)
            {
                if (!StringComparer.Ordinal.Equals(ordered[i - 1].Key, ordered[i].Key)) continue;
                if (!StringComparer.Ordinal.Equals(ordered[i - 1].Value, ordered[i].Value)) throw new ArgumentException("Conflicting OSM tag values share the same key: " + ordered[i].Key, nameof(tags));
                throw new ArgumentException("Duplicate OSM tag key is not canonical: " + ordered[i].Key, nameof(tags));
            }
            return ordered;
        }

        internal static string TagsCanonical(IReadOnlyList<TransportTag> tags)
        {
            StringBuilder b = new StringBuilder();
            for (int i = 0; i < tags.Count; i++)
            {
                b.Append(Escape(tags[i].Key)).Append('=').Append(Escape(tags[i].Value)).Append(';');
            }
            return b.ToString();
        }

        internal static string Escape(string value) => (value ?? string.Empty).Replace("\\", "\\\\").Replace("|", "\\|").Replace(";", "\\;").Replace("=", "\\=").Replace("\r", "\\r").Replace("\n", "\\n");
    }

    public sealed class TransportWay
    {
        private readonly long[] _nodeIds;
        private readonly TransportTag[] _tags;

        public TransportWay(long osmWayId, IEnumerable<long> orderedNodeIds, IEnumerable<TransportTag>? tags = null)
        {
            if (osmWayId <= 0) throw new ArgumentOutOfRangeException(nameof(osmWayId));
            if (orderedNodeIds == null) throw new ArgumentNullException(nameof(orderedNodeIds));
            _nodeIds = orderedNodeIds.ToArray();
            if (_nodeIds.Length < 2) throw new ArgumentException("Transport way must contain at least two ordered node references.", nameof(orderedNodeIds));
            if (_nodeIds.Any(x => x <= 0)) throw new ArgumentException("OSM way node references must be positive.", nameof(orderedNodeIds));
            OsmWayId = osmWayId;
            SourceIdentity = new TransportSourceIdentity("openstreetmap", TransportSourceElementType.Way, osmWayId);
            _tags = TransportNode.NormalizeTags(tags);
            OrderedNodeIds = Array.AsReadOnly(_nodeIds);
            Tags = Array.AsReadOnly(_tags);
            Semantics = new TransportWaySemantics(Tags, osmWayId);
        }

        public long OsmWayId { get; }
        public TransportSourceIdentity SourceIdentity { get; }
        public IReadOnlyList<long> OrderedNodeIds { get; }
        public IReadOnlyList<TransportTag> Tags { get; }
        public TransportWaySemantics Semantics { get; }
        internal string CanonicalMetadata() => "way|" + OsmWayId.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(",", _nodeIds.Select(x => x.ToString(CultureInfo.InvariantCulture))) + "|" + TransportNode.TagsCanonical(_tags);
    }

    public sealed class TransportRelation
    {
        private readonly TransportRelationMember[] _members;
        private readonly TransportTag[] _tags;

        public TransportRelation(long osmRelationId, IEnumerable<TransportRelationMember> orderedMembers, IEnumerable<TransportTag>? tags = null)
        {
            if (osmRelationId <= 0) throw new ArgumentOutOfRangeException(nameof(osmRelationId));
            if (orderedMembers == null) throw new ArgumentNullException(nameof(orderedMembers));
            OsmRelationId = osmRelationId;
            SourceIdentity = new TransportSourceIdentity("openstreetmap", TransportSourceElementType.Relation, osmRelationId);
            _members = orderedMembers.ToArray();
            _tags = TransportNode.NormalizeTags(tags);
            OrderedMembers = Array.AsReadOnly(_members);
            Tags = Array.AsReadOnly(_tags);
            Semantics = new TransportRelationSemantics(Tags);
        }

        public long OsmRelationId { get; }
        public TransportSourceIdentity SourceIdentity { get; }
        public IReadOnlyList<TransportRelationMember> OrderedMembers { get; }
        public IReadOnlyList<TransportTag> Tags { get; }
        public TransportRelationSemantics Semantics { get; }
        internal string CanonicalMetadata()
        {
            StringBuilder b = new StringBuilder("relation|");
            b.Append(OsmRelationId.ToString(CultureInfo.InvariantCulture)).Append('|');
            for (int i = 0; i < _members.Length; i++)
            {
                b.Append((int)_members[i].MemberType).Append(':').Append(_members[i].Reference.ToString(CultureInfo.InvariantCulture)).Append(':').Append(TransportNode.Escape(_members[i].Role)).Append(';');
            }
            return b.Append('|').Append(TransportNode.TagsCanonical(_tags)).ToString();
        }
    }

    public sealed class TransportSourceDisposition
    {
        public TransportSourceDisposition(TransportSourceElementType elementType, long sourceId, TransportSourceDispositionKind disposition, string reason)
        {
            if (sourceId <= 0) throw new ArgumentOutOfRangeException(nameof(sourceId));
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Disposition reason is required.", nameof(reason));
            ElementType = elementType;
            SourceId = sourceId;
            Disposition = disposition;
            Reason = reason.Trim();
        }

        public TransportSourceElementType ElementType { get; }
        public long SourceId { get; }
        public TransportSourceDispositionKind Disposition { get; }
        public string Reason { get; }
        public string StableKey => ((int)ElementType).ToString(CultureInfo.InvariantCulture) + ":" + SourceId.ToString(CultureInfo.InvariantCulture);
    }

    public sealed class TransportDataset
    {
        private readonly TransportNode[] _nodes;
        private readonly TransportWay[] _ways;
        private readonly TransportRelation[] _relations;
        private readonly TransportSourceDisposition[] _dispositions;
        private readonly Dictionary<long, TransportNode> _nodeById;
        private readonly Dictionary<long, TransportWay> _wayById;
        private readonly Dictionary<long, TransportRelation> _relationById;
        private readonly Dictionary<long, string[]> _routeReferencesByWay;
        private readonly Dictionary<long, long[]> _routeRelationIdsByWay;

        public TransportDataset(
            IEnumerable<TransportNode> nodes,
            IEnumerable<TransportWay> ways,
            IEnumerable<TransportRelation> relations,
            IEnumerable<TransportSourceDisposition>? dispositions = null)
        {
            _nodes = Normalize(nodes ?? throw new ArgumentNullException(nameof(nodes)), x => x.OsmNodeId, x => x.CanonicalMetadata(), "node");
            _ways = Normalize(ways ?? throw new ArgumentNullException(nameof(ways)), x => x.OsmWayId, x => x.CanonicalMetadata(), "way");
            _relations = Normalize(relations ?? throw new ArgumentNullException(nameof(relations)), x => x.OsmRelationId, x => x.CanonicalMetadata(), "relation");
            _dispositions = (dispositions ?? Array.Empty<TransportSourceDisposition>())
                .OrderBy(x => (int)x.ElementType)
                .ThenBy(x => x.SourceId)
                .ThenBy(x => (int)x.Disposition)
                .ThenBy(x => x.Reason, StringComparer.Ordinal)
                .ToArray();
            _nodeById = _nodes.ToDictionary(x => x.OsmNodeId);
            _wayById = _ways.ToDictionary(x => x.OsmWayId);
            _relationById = _relations.ToDictionary(x => x.OsmRelationId);
            Dictionary<long, HashSet<string>> routeRefs = new Dictionary<long, HashSet<string>>();
            Dictionary<long, HashSet<long>> routeIds = new Dictionary<long, HashSet<long>>();
            foreach (TransportRelation relation in _relations.Where(x => x.Semantics.IsRoute && x.Semantics.Reference.Length != 0))
                foreach (long wayId in relation.OrderedMembers.Where(x => x.MemberType == TransportRelationMemberType.Way).Select(x => x.Reference).Distinct())
                {
                    if (!routeRefs.TryGetValue(wayId, out HashSet<string>? references)) routeRefs.Add(wayId, references = new HashSet<string>(StringComparer.Ordinal));
                    if (!routeIds.TryGetValue(wayId, out HashSet<long>? ids)) routeIds.Add(wayId, ids = new HashSet<long>());
                    references.Add(relation.Semantics.Reference); ids.Add(relation.OsmRelationId);
                }
            _routeReferencesByWay = routeRefs.ToDictionary(x => x.Key, x => x.Value.OrderBy(v => v, StringComparer.Ordinal).ToArray());
            _routeRelationIdsByWay = routeIds.ToDictionary(x => x.Key, x => x.Value.OrderBy(v => v).ToArray());
            for (int i = 1; i < _dispositions.Length; i++)
            {
                if (StringComparer.Ordinal.Equals(_dispositions[i - 1].StableKey, _dispositions[i].StableKey))
                    throw new ArgumentException("A source element has multiple transport dispositions: " + _dispositions[i].StableKey, nameof(dispositions));
            }
            Nodes = Array.AsReadOnly(_nodes);
            Ways = Array.AsReadOnly(_ways);
            Relations = Array.AsReadOnly(_relations);
            Dispositions = Array.AsReadOnly(_dispositions);
            ValidateReferences();
            ValidateDispositions();
        }

        public IReadOnlyList<TransportNode> Nodes { get; }
        public IReadOnlyList<TransportWay> Ways { get; }
        public IReadOnlyList<TransportRelation> Relations { get; }
        public IReadOnlyList<TransportSourceDisposition> Dispositions { get; }
        public int RepresentedFeatureCount => checked(_nodes.Length + _ways.Length + _relations.Length);

        public TransportNode GetNode(long osmNodeId)
        {
            if (!_nodeById.TryGetValue(osmNodeId, out TransportNode? node)) throw new KeyNotFoundException("OSM node not found: " + osmNodeId.ToString(CultureInfo.InvariantCulture));
            return node;
        }

        public TransportWay GetWay(long osmWayId)
        {
            if (!_wayById.TryGetValue(osmWayId, out TransportWay? way)) throw new KeyNotFoundException("OSM way not found: " + osmWayId.ToString(CultureInfo.InvariantCulture));
            return way;
        }

        public TransportRelation GetRelation(long osmRelationId)
        {
            if (!_relationById.TryGetValue(osmRelationId, out TransportRelation? relation)) throw new KeyNotFoundException("OSM relation not found: " + osmRelationId.ToString(CultureInfo.InvariantCulture));
            return relation;
        }

        public bool IsRelationMemberResolved(TransportRelationMember member)
        {
            if (member == null) throw new ArgumentNullException(nameof(member));
            return member.MemberType == TransportRelationMemberType.Node ? _nodes.Any(x => x.OsmNodeId == member.Reference)
                : member.MemberType == TransportRelationMemberType.Way ? _ways.Any(x => x.OsmWayId == member.Reference)
                : _relations.Any(x => x.OsmRelationId == member.Reference);
        }

        /// <summary>
        /// Returns source-level naming/ref evidence for a way, enriched with route
        /// relation refs that directly contain that source way. This does not group
        /// ways into final streets or assign a CS2 name.
        /// </summary>
        public StreetIdentity GetStreetIdentity(long osmWayId)
        {
            TransportWay way = GetWay(osmWayId);
            string[] routeRefs = _routeReferencesByWay.TryGetValue(osmWayId, out string[]? indexedRefs) ? indexedRefs : Array.Empty<string>();
            return new StreetIdentity(
                way.Semantics.Name,
                way.Semantics.OfficialName,
                way.Semantics.AlternateName,
                way.Semantics.Reference,
                way.OsmWayId,
                routeRefs,
                new[] { way.OsmWayId });
        }

        public IReadOnlyList<long> GetRouteRelationIdsForWay(long osmWayId)
            => _routeRelationIdsByWay.TryGetValue(osmWayId, out long[]? ids) ? Array.AsReadOnly(ids) : Array.Empty<long>();

        public string ToCanonicalMetadata()
        {
            StringBuilder b = new StringBuilder("transport.schema=worldengine-canonical-osm-transport/1\n");
            foreach (TransportNode node in _nodes) b.Append(node.CanonicalMetadata()).Append('\n');
            foreach (TransportWay way in _ways) b.Append(way.CanonicalMetadata()).Append('\n');
            foreach (TransportRelation relation in _relations) b.Append(relation.CanonicalMetadata()).Append('\n');
            foreach (TransportSourceDisposition disposition in _dispositions)
            {
                b.Append("disposition|")
                    .Append((int)disposition.ElementType).Append('|')
                    .Append(disposition.SourceId.ToString(CultureInfo.InvariantCulture)).Append('|')
                    .Append((int)disposition.Disposition).Append('|')
                    .Append(TransportNode.Escape(disposition.Reason)).Append('\n');
            }
            return b.ToString();
        }

        public static TransportDataset Merge(IEnumerable<TransportDataset> datasets)
        {
            if (datasets == null) throw new ArgumentNullException(nameof(datasets));
            TransportDataset[] all = datasets.ToArray();
            if (all.Length == 0) return new TransportDataset(Array.Empty<TransportNode>(), Array.Empty<TransportWay>(), Array.Empty<TransportRelation>());
            return new TransportDataset(
                all.SelectMany(x => x.Nodes),
                all.SelectMany(x => x.Ways),
                all.SelectMany(x => x.Relations),
                MergeDispositions(all.SelectMany(x => x.Dispositions)));
        }

        private void ValidateReferences()
        {
            HashSet<long> nodeIds = new HashSet<long>(_nodes.Select(x => x.OsmNodeId));
            foreach (TransportWay way in _ways)
            {
                foreach (long nodeId in way.OrderedNodeIds)
                {
                    if (!nodeIds.Contains(nodeId)) throw new InvalidOperationException("Transport way " + way.OsmWayId.ToString(CultureInfo.InvariantCulture) + " references missing node " + nodeId.ToString(CultureInfo.InvariantCulture) + ".");
                }
            }
            // Relation membership is source identity evidence, not a guarantee that
            // every member geometry is present in this AOI slice. Long route relations
            // commonly contain remote members. Their ordered IDs/roles are preserved
            // as external references and can be resolved by later provider/topology
            // stages when needed. Way->node references remain strict because missing
            // nodes would make represented source geometry malformed.
        }

        private void ValidateDispositions()
        {
            // A represented canonical element must always carry explicit source
            // disposition evidence, and a Represented disposition may not point to
            // an element that is absent from the canonical dataset. Skipped records
            // are allowed to be absent because their stable source ID + reason is the
            // deliberate record of that policy decision.
            Dictionary<string, TransportSourceDisposition> byKey = _dispositions.ToDictionary(x => x.StableKey, StringComparer.Ordinal);
            foreach (TransportNode node in _nodes) RequireRepresentedDisposition(byKey, TransportSourceElementType.Node, node.OsmNodeId);
            foreach (TransportWay way in _ways) RequireRepresentedDisposition(byKey, TransportSourceElementType.Way, way.OsmWayId);
            foreach (TransportRelation relation in _relations) RequireRepresentedDisposition(byKey, TransportSourceElementType.Relation, relation.OsmRelationId);

            HashSet<long> nodeIds = new HashSet<long>(_nodes.Select(x => x.OsmNodeId));
            HashSet<long> wayIds = new HashSet<long>(_ways.Select(x => x.OsmWayId));
            HashSet<long> relationIds = new HashSet<long>(_relations.Select(x => x.OsmRelationId));
            foreach (TransportSourceDisposition disposition in _dispositions)
            {
                if (disposition.Disposition != TransportSourceDispositionKind.Represented) continue;
                bool exists = disposition.ElementType == TransportSourceElementType.Node ? nodeIds.Contains(disposition.SourceId)
                    : disposition.ElementType == TransportSourceElementType.Way ? wayIds.Contains(disposition.SourceId)
                    : relationIds.Contains(disposition.SourceId);
                if (!exists) throw new ArgumentException("Represented transport disposition points to a missing canonical source element: " + disposition.StableKey + ".");
            }
        }

        private static void RequireRepresentedDisposition(
            IReadOnlyDictionary<string, TransportSourceDisposition> dispositions,
            TransportSourceElementType elementType,
            long sourceId)
        {
            string key = ((int)elementType).ToString(CultureInfo.InvariantCulture) + ":" + sourceId.ToString(CultureInfo.InvariantCulture);
            TransportSourceDisposition? disposition;
            if (!dispositions.TryGetValue(key, out disposition) || disposition == null || disposition.Disposition != TransportSourceDispositionKind.Represented)
                throw new ArgumentException("Canonical transport source element is missing an explicit represented disposition: " + key + ".");
        }

        private static T[] Normalize<T>(IEnumerable<T> values, Func<T, long> id, Func<T, string> canonical, string label)
        {
            List<T> result = new List<T>();
            foreach (IGrouping<long, T> group in values.GroupBy(id).OrderBy(x => x.Key))
            {
                T first = group.First();
                // Only ways and nodes repeated at a section boundary need comparison.
                string? expected = null;
                foreach (T other in group.Skip(1))
                {
                    if (!StringComparer.Ordinal.Equals(expected ??= canonical(first), canonical(other))) throw new ArgumentException("Conflicting OSM " + label + " records share source ID " + group.Key.ToString(CultureInfo.InvariantCulture) + ".");
                }
                result.Add(first);
            }
            return result.OrderBy(id).ToArray();
        }

        private static IEnumerable<TransportSourceDisposition> MergeDispositions(IEnumerable<TransportSourceDisposition> source)
        {
            foreach (IGrouping<string, TransportSourceDisposition> group in source.GroupBy(x => x.StableKey, StringComparer.Ordinal).OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                TransportSourceDisposition[] values = group.ToArray();
                TransportSourceDisposition? represented = values.FirstOrDefault(x => x.Disposition == TransportSourceDispositionKind.Represented);
                if (represented != null)
                {
                    string reason = represented.ElementType == TransportSourceElementType.Node ? "represented-canonical-transport-node"
                        : represented.ElementType == TransportSourceElementType.Way ? "represented-canonical-transport-way"
                        : "represented-canonical-transport-relation";
                    yield return new TransportSourceDisposition(represented.ElementType, represented.SourceId, TransportSourceDispositionKind.Represented, reason);
                    continue;
                }

                TransportSourceDisposition first = values[0];
                string mergedReason = string.Join("|", values.Select(x => x.Reason).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal));
                yield return new TransportSourceDisposition(first.ElementType, first.SourceId, TransportSourceDispositionKind.SkippedByPolicy, mergedReason);
            }
        }
    }
}
