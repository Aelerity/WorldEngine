using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Transport.Topology
{
    public enum TransportGraphNetworkFamily
    {
        Road = 0,
        Rail = 1,
        Tram = 2,
        Path = 3,
        Ferry = 4
    }

    [Flags]
    public enum ProtectedNodeReason
    {
        None = 0,
        WayEndpoint = 1 << 0,
        SharedSourceNode = 1 << 1,
        Intersection = 1 << 2,
        BoundaryCrossing = 1 << 3,
        BridgeTransition = 1 << 4,
        TunnelTransition = 1 << 5,
        LayerTransition = 1 << 6,
        RoundaboutConnector = 1 << 7,
        RailwayCrossing = 1 << 8,
        ModeTransition = 1 << 9,
        ClassificationTransition = 1 << 10,
        NameOrRefTransition = 1 << 11,
        RestrictionVia = 1 << 12,
        RelationAnchor = 1 << 13,
        OutsideConnectionCandidate = 1 << 14,
        SourceControl = 1 << 15,
        GradeSemanticTransition = 1 << 16
    }

    public enum TransportGraphBoundarySide
    {
        None = 0,
        West = 1,
        East = 2,
        South = 3,
        North = 4
    }

    public enum TransportGraphBoundaryDirection
    {
        None = 0,
        Entering = 1,
        Exiting = 2,
        Touching = 3
    }

    public enum TransportGraphCompilationOutcomeKind
    {
        Represented = 0,
        SkippedBySourcePolicy = 1,
        OutsideAreaOfInterest = 2,
        Invalid = 3
    }

    public enum TransportGraphDiagnosticSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    public sealed class TransportGraphShapePoint : IEquatable<TransportGraphShapePoint>
    {
        public TransportGraphShapePoint(
            LocalCoordinate coordinate,
            long? sourceNodeId,
            int sourceSegmentIndex,
            double sourceSegmentFraction,
            bool isSyntheticBoundary)
        {
            if (sourceNodeId.HasValue && sourceNodeId.Value <= 0) throw new ArgumentOutOfRangeException(nameof(sourceNodeId));
            if (sourceSegmentIndex < 0) throw new ArgumentOutOfRangeException(nameof(sourceSegmentIndex));
            if (double.IsNaN(sourceSegmentFraction) || double.IsInfinity(sourceSegmentFraction) || sourceSegmentFraction < 0d || sourceSegmentFraction > 1d)
                throw new ArgumentOutOfRangeException(nameof(sourceSegmentFraction));
            Coordinate = coordinate;
            SourceNodeId = sourceNodeId;
            SourceSegmentIndex = sourceSegmentIndex;
            SourceSegmentFraction = sourceSegmentFraction == 0d ? 0d : sourceSegmentFraction;
            IsSyntheticBoundary = isSyntheticBoundary;
        }

        public LocalCoordinate Coordinate { get; }
        public long? SourceNodeId { get; }
        public int SourceSegmentIndex { get; }
        public double SourceSegmentFraction { get; }
        public bool IsSyntheticBoundary { get; }

        public bool Equals(TransportGraphShapePoint? other)
        {
            return other != null
                && Coordinate.Equals(other.Coordinate)
                && SourceNodeId == other.SourceNodeId
                && SourceSegmentIndex == other.SourceSegmentIndex
                && SourceSegmentFraction.Equals(other.SourceSegmentFraction)
                && IsSyntheticBoundary == other.IsSyntheticBoundary;
        }

        public override bool Equals(object? obj) => Equals(obj as TransportGraphShapePoint);
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Coordinate.GetHashCode();
                hash = (hash * 397) ^ SourceNodeId.GetHashCode();
                hash = (hash * 397) ^ SourceSegmentIndex;
                hash = (hash * 397) ^ SourceSegmentFraction.GetHashCode();
                hash = (hash * 397) ^ IsSyntheticBoundary.GetHashCode();
                return hash;
            }
        }
    }

    public sealed class TransportGraphNode
    {
        private readonly long[] _sourceWayIds;

        public TransportGraphNode(
            string stableId,
            string physicalNodeId,
            LocalCoordinate coordinate,
            TransportGraphNetworkFamily networkFamily,
            TransportModeClass routingModes,
            ProtectedNodeReason protectedReasons,
            long? sourceNodeId,
            TransportGraphBoundarySide boundarySide,
            TransportGraphBoundaryDirection boundaryDirection,
            IEnumerable<long> sourceWayIds)
        {
            if (string.IsNullOrWhiteSpace(stableId)) throw new ArgumentException("Graph node stable ID is required.", nameof(stableId));
            if (string.IsNullOrWhiteSpace(physicalNodeId)) throw new ArgumentException("Physical node ID is required.", nameof(physicalNodeId));
            if (sourceNodeId.HasValue && sourceNodeId.Value <= 0) throw new ArgumentOutOfRangeException(nameof(sourceNodeId));
            StableId = stableId.Trim();
            PhysicalNodeId = physicalNodeId.Trim();
            Coordinate = coordinate;
            NetworkFamily = networkFamily;
            RoutingModes = routingModes;
            ProtectedReasons = protectedReasons;
            SourceNodeId = sourceNodeId;
            BoundarySide = boundarySide;
            BoundaryDirection = boundaryDirection;
            _sourceWayIds = (sourceWayIds ?? throw new ArgumentNullException(nameof(sourceWayIds))).Distinct().OrderBy(x => x).ToArray();
            if (_sourceWayIds.Any(x => x <= 0)) throw new ArgumentException("Graph node source way IDs must be positive.", nameof(sourceWayIds));
            SourceWayIds = Array.AsReadOnly(_sourceWayIds);
        }

        public string StableId { get; }
        public string PhysicalNodeId { get; }
        public LocalCoordinate Coordinate { get; }
        public TransportGraphNetworkFamily NetworkFamily { get; }
        public TransportModeClass RoutingModes { get; }
        public ProtectedNodeReason ProtectedReasons { get; }
        public long? SourceNodeId { get; }
        public TransportGraphBoundarySide BoundarySide { get; }
        public TransportGraphBoundaryDirection BoundaryDirection { get; }
        public IReadOnlyList<long> SourceWayIds { get; }
        public bool IsBoundary => BoundarySide != TransportGraphBoundarySide.None;
        public bool IsProtected => ProtectedReasons != ProtectedNodeReason.None;

        internal string CanonicalMetadata()
        {
            return "node|" + Escape(StableId)
                + "|" + Escape(PhysicalNodeId)
                + "|" + LegacyGraphNumber.Format(Coordinate.X)
                + "|" + LegacyGraphNumber.Format(Coordinate.Z)
                + "|" + ((int)NetworkFamily).ToString(CultureInfo.InvariantCulture)
                + "|" + ((int)RoutingModes).ToString(CultureInfo.InvariantCulture)
                + "|" + ((int)ProtectedReasons).ToString(CultureInfo.InvariantCulture)
                + "|" + (SourceNodeId.HasValue ? SourceNodeId.Value.ToString(CultureInfo.InvariantCulture) : string.Empty)
                + "|" + ((int)BoundarySide).ToString(CultureInfo.InvariantCulture)
                + "|" + ((int)BoundaryDirection).ToString(CultureInfo.InvariantCulture)
                + "|" + string.Join(",", _sourceWayIds.Select(x => x.ToString(CultureInfo.InvariantCulture)));
        }

        internal static string Escape(string value)
        {
            return (value ?? string.Empty).Replace("\\", "\\\\").Replace("|", "\\|").Replace(";", "\\;").Replace("\r", "\\r").Replace("\n", "\\n");
        }
    }

    public sealed class TransportGraphEdge
    {
        private readonly TransportGraphShapePoint[] _shape;
        private readonly long[] _sourceRelationIds;

        public TransportGraphEdge(
            string stableId,
            string fromNodeId,
            string toNodeId,
            IEnumerable<TransportGraphShapePoint> shape,
            long sourceWayId,
            int splitOrdinal,
            int sourceStartNodeOrdinal,
            int sourceEndNodeOrdinal,
            TransportGraphNetworkFamily networkFamily,
            TransportModeClass modes,
            TransportOnewayDirection oneway,
            string classification,
            bool isBridge,
            bool isTunnel,
            int? layer,
            bool layerExplicit,
            string covered,
            string location,
            string primaryName,
            string reference,
            bool boundaryClipped,
            IEnumerable<long>? sourceRelationIds = null)
        {
            if (string.IsNullOrWhiteSpace(stableId)) throw new ArgumentException("Graph edge stable ID is required.", nameof(stableId));
            if (string.IsNullOrWhiteSpace(fromNodeId)) throw new ArgumentException("Graph edge from-node ID is required.", nameof(fromNodeId));
            if (string.IsNullOrWhiteSpace(toNodeId)) throw new ArgumentException("Graph edge to-node ID is required.", nameof(toNodeId));
            if (shape == null) throw new ArgumentNullException(nameof(shape));
            if (sourceWayId <= 0) throw new ArgumentOutOfRangeException(nameof(sourceWayId));
            if (splitOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(splitOrdinal));
            if (sourceStartNodeOrdinal < 0 || sourceEndNodeOrdinal < sourceStartNodeOrdinal) throw new ArgumentOutOfRangeException(nameof(sourceStartNodeOrdinal));
            StableId = stableId.Trim();
            FromNodeId = fromNodeId.Trim();
            ToNodeId = toNodeId.Trim();
            _shape = shape.ToArray();
            Shape = Array.AsReadOnly(_shape);
            SourceWayId = sourceWayId;
            SplitOrdinal = splitOrdinal;
            SourceStartNodeOrdinal = sourceStartNodeOrdinal;
            SourceEndNodeOrdinal = sourceEndNodeOrdinal;
            NetworkFamily = networkFamily;
            Modes = modes;
            Oneway = oneway;
            Classification = classification ?? string.Empty;
            IsBridge = isBridge;
            IsTunnel = isTunnel;
            Layer = layer;
            LayerExplicit = layerExplicit;
            Covered = covered ?? string.Empty;
            Location = location ?? string.Empty;
            PrimaryName = primaryName ?? string.Empty;
            Reference = reference ?? string.Empty;
            BoundaryClipped = boundaryClipped;
            _sourceRelationIds = (sourceRelationIds ?? Array.Empty<long>()).Distinct().OrderBy(x => x).ToArray();
            if (_sourceRelationIds.Any(x => x <= 0)) throw new ArgumentException("Source relation IDs must be positive.", nameof(sourceRelationIds));
            SourceRelationIds = Array.AsReadOnly(_sourceRelationIds);
        }

        public string StableId { get; }
        public string FromNodeId { get; }
        public string ToNodeId { get; }
        public IReadOnlyList<TransportGraphShapePoint> Shape { get; }
        public long SourceWayId { get; }
        public int SplitOrdinal { get; }
        public int SourceStartNodeOrdinal { get; }
        public int SourceEndNodeOrdinal { get; }
        public TransportGraphNetworkFamily NetworkFamily { get; }
        public TransportModeClass Modes { get; }
        public TransportOnewayDirection Oneway { get; }
        public string Classification { get; }
        public bool IsBridge { get; }
        public bool IsTunnel { get; }
        public int? Layer { get; }
        public bool LayerExplicit { get; }
        public string Covered { get; }
        public string Location { get; }
        public string PrimaryName { get; }
        public string Reference { get; }
        public bool BoundaryClipped { get; }
        public IReadOnlyList<long> SourceRelationIds { get; }

        internal string CanonicalMetadata()
        {
            StringBuilder b = new StringBuilder();
            b.Append("edge|").Append(TransportGraphNode.Escape(StableId))
                .Append('|').Append(TransportGraphNode.Escape(FromNodeId))
                .Append('|').Append(TransportGraphNode.Escape(ToNodeId))
                .Append('|').Append(SourceWayId.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(SplitOrdinal.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(SourceStartNodeOrdinal.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(SourceEndNodeOrdinal.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append((int)NetworkFamily)
                .Append('|').Append((int)Modes)
                .Append('|').Append((int)Oneway)
                .Append('|').Append(TransportGraphNode.Escape(Classification))
                .Append('|').Append(IsBridge ? "1" : "0")
                .Append('|').Append(IsTunnel ? "1" : "0")
                .Append('|').Append(Layer.HasValue ? Layer.Value.ToString(CultureInfo.InvariantCulture) : string.Empty)
                .Append('|').Append(LayerExplicit ? "1" : "0")
                .Append('|').Append(TransportGraphNode.Escape(Covered))
                .Append('|').Append(TransportGraphNode.Escape(Location))
                .Append('|').Append(TransportGraphNode.Escape(PrimaryName))
                .Append('|').Append(TransportGraphNode.Escape(Reference))
                .Append('|').Append(BoundaryClipped ? "1" : "0")
                .Append('|').Append(string.Join(",", _sourceRelationIds.Select(x => x.ToString(CultureInfo.InvariantCulture))));
            for (int i = 0; i < _shape.Length; i++)
            {
                TransportGraphShapePoint p = _shape[i];
                b.Append("|p:")
                    .Append(LegacyGraphNumber.Format(p.Coordinate.X)).Append(',')
                    .Append(LegacyGraphNumber.Format(p.Coordinate.Z)).Append(',')
                    .Append(p.SourceNodeId.HasValue ? p.SourceNodeId.Value.ToString(CultureInfo.InvariantCulture) : string.Empty).Append(',')
                    .Append(p.SourceSegmentIndex.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(LegacyGraphNumber.Format(p.SourceSegmentFraction)).Append(',')
                    .Append(p.IsSyntheticBoundary ? "1" : "0");
            }
            return b.ToString();
        }
    }

    public sealed class TransportGraphRelationMemberMapping
    {
        private readonly string[] _graphNodeIds;
        private readonly string[] _graphEdgeIds;

        public TransportGraphRelationMemberMapping(
            int memberOrdinal,
            TransportRelationMemberType memberType,
            long sourceReference,
            string role,
            bool locallyResolved,
            IEnumerable<string>? graphNodeIds,
            IEnumerable<string>? graphEdgeIds)
        {
            if (memberOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(memberOrdinal));
            if (sourceReference <= 0) throw new ArgumentOutOfRangeException(nameof(sourceReference));
            MemberOrdinal = memberOrdinal;
            MemberType = memberType;
            SourceReference = sourceReference;
            Role = role ?? string.Empty;
            LocallyResolved = locallyResolved;
            _graphNodeIds = (graphNodeIds ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            _graphEdgeIds = (graphEdgeIds ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            GraphNodeIds = Array.AsReadOnly(_graphNodeIds);
            GraphEdgeIds = Array.AsReadOnly(_graphEdgeIds);
        }

        public int MemberOrdinal { get; }
        public TransportRelationMemberType MemberType { get; }
        public long SourceReference { get; }
        public string Role { get; }
        public bool LocallyResolved { get; }
        public IReadOnlyList<string> GraphNodeIds { get; }
        public IReadOnlyList<string> GraphEdgeIds { get; }
    }

    public sealed class TransportGraphRelationMapping
    {
        private readonly TransportGraphRelationMemberMapping[] _members;

        public TransportGraphRelationMapping(
            long sourceRelationId,
            string relationType,
            string restriction,
            string route,
            IEnumerable<TransportGraphRelationMemberMapping> orderedMembers)
        {
            if (sourceRelationId <= 0) throw new ArgumentOutOfRangeException(nameof(sourceRelationId));
            if (orderedMembers == null) throw new ArgumentNullException(nameof(orderedMembers));
            SourceRelationId = sourceRelationId;
            RelationType = relationType ?? string.Empty;
            Restriction = restriction ?? string.Empty;
            Route = route ?? string.Empty;
            _members = orderedMembers.OrderBy(x => x.MemberOrdinal).ToArray();
            for (int i = 0; i < _members.Length; i++)
            {
                if (_members[i].MemberOrdinal != i) throw new ArgumentException("Relation member ordinals must be contiguous and preserve source order.", nameof(orderedMembers));
            }
            OrderedMembers = Array.AsReadOnly(_members);
        }

        public long SourceRelationId { get; }
        public string RelationType { get; }
        public string Restriction { get; }
        public string Route { get; }
        public IReadOnlyList<TransportGraphRelationMemberMapping> OrderedMembers { get; }
    }

    public sealed class TransportGraphWayOutcome
    {
        private readonly string[] _graphEdgeIds;

        public TransportGraphWayOutcome(
            long sourceWayId,
            TransportGraphCompilationOutcomeKind outcome,
            string reason,
            double sourceLengthMeters,
            double representedLengthMeters,
            IEnumerable<string>? graphEdgeIds)
        {
            if (sourceWayId <= 0) throw new ArgumentOutOfRangeException(nameof(sourceWayId));
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Compilation outcome reason is required.", nameof(reason));
            if (!FiniteNonNegative(sourceLengthMeters) || !FiniteNonNegative(representedLengthMeters)) throw new ArgumentOutOfRangeException(nameof(sourceLengthMeters));
            SourceWayId = sourceWayId;
            Outcome = outcome;
            Reason = reason.Trim();
            SourceLengthMeters = sourceLengthMeters;
            RepresentedLengthMeters = representedLengthMeters;
            _graphEdgeIds = (graphEdgeIds ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            GraphEdgeIds = Array.AsReadOnly(_graphEdgeIds);
        }

        public long SourceWayId { get; }
        public TransportGraphCompilationOutcomeKind Outcome { get; }
        public string Reason { get; }
        public double SourceLengthMeters { get; }
        public double RepresentedLengthMeters { get; }
        public double ClippedOutsideLengthMeters => Math.Max(0d, SourceLengthMeters - RepresentedLengthMeters);
        public IReadOnlyList<string> GraphEdgeIds { get; }

        private static bool FiniteNonNegative(double value) => !double.IsNaN(value) && !double.IsInfinity(value) && value >= 0d;
    }

    public sealed class TransportGraphDiagnostic
    {
        public TransportGraphDiagnostic(TransportGraphDiagnosticSeverity severity, string code, string sourceStableId, string message)
        {
            if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("Diagnostic code is required.", nameof(code));
            if (string.IsNullOrWhiteSpace(message)) throw new ArgumentException("Diagnostic message is required.", nameof(message));
            Severity = severity;
            Code = code.Trim();
            SourceStableId = sourceStableId ?? string.Empty;
            Message = message.Trim();
        }

        public TransportGraphDiagnosticSeverity Severity { get; }
        public string Code { get; }
        public string SourceStableId { get; }
        public string Message { get; }
    }

    public sealed class TransportGraphClassMetric
    {
        public TransportGraphClassMetric(string classification, double sourceLengthMeters, double representedLengthMeters)
        {
            Classification = classification ?? string.Empty;
            if (double.IsNaN(sourceLengthMeters) || double.IsInfinity(sourceLengthMeters) || sourceLengthMeters < 0d) throw new ArgumentOutOfRangeException(nameof(sourceLengthMeters));
            if (double.IsNaN(representedLengthMeters) || double.IsInfinity(representedLengthMeters) || representedLengthMeters < 0d) throw new ArgumentOutOfRangeException(nameof(representedLengthMeters));
            SourceLengthMeters = sourceLengthMeters;
            RepresentedLengthMeters = representedLengthMeters;
        }

        public string Classification { get; }
        public double SourceLengthMeters { get; }
        public double RepresentedLengthMeters { get; }
        public double RepresentedPercent => SourceLengthMeters <= 0d ? 100d : Math.Min(100d, RepresentedLengthMeters * 100d / SourceLengthMeters);
    }

    public sealed class TransportGraphNodeDegreeMetric
    {
        public TransportGraphNodeDegreeMetric(string nodeId, int degree)
        {
            if (string.IsNullOrWhiteSpace(nodeId)) throw new ArgumentException("Node ID is required.", nameof(nodeId));
            if (degree < 0) throw new ArgumentOutOfRangeException(nameof(degree));
            NodeId = nodeId;
            Degree = degree;
        }

        public string NodeId { get; }
        public int Degree { get; }
    }

    public sealed class TransportGraphCompilationReport
    {
        private readonly TransportGraphWayOutcome[] _wayOutcomes;
        private readonly TransportGraphDiagnostic[] _diagnostics;
        private readonly TransportGraphClassMetric[] _classMetrics;
        private readonly TransportGraphNodeDegreeMetric[] _nodeDegrees;

        public TransportGraphCompilationReport(
            IEnumerable<TransportGraphWayOutcome> wayOutcomes,
            IEnumerable<TransportGraphDiagnostic> diagnostics,
            IEnumerable<TransportGraphClassMetric> classMetrics,
            IEnumerable<TransportGraphNodeDegreeMetric> nodeDegrees,
            int connectedComponentCount,
            int boundaryCrossingCount,
            int protectedNodeCount,
            int gradeSeparatedCrossingCount,
            int potentialUnresolvedCrossingCount)
        {
            _wayOutcomes = (wayOutcomes ?? throw new ArgumentNullException(nameof(wayOutcomes))).OrderBy(x => x.SourceWayId).ToArray();
            _diagnostics = (diagnostics ?? throw new ArgumentNullException(nameof(diagnostics)))
                .OrderBy(x => (int)x.Severity).ThenBy(x => x.Code, StringComparer.Ordinal).ThenBy(x => x.SourceStableId, StringComparer.Ordinal).ThenBy(x => x.Message, StringComparer.Ordinal).ToArray();
            _classMetrics = (classMetrics ?? throw new ArgumentNullException(nameof(classMetrics))).OrderBy(x => x.Classification, StringComparer.Ordinal).ToArray();
            _nodeDegrees = (nodeDegrees ?? throw new ArgumentNullException(nameof(nodeDegrees))).OrderBy(x => x.NodeId, StringComparer.Ordinal).ToArray();
            if (connectedComponentCount < 0 || boundaryCrossingCount < 0 || protectedNodeCount < 0 || gradeSeparatedCrossingCount < 0 || potentialUnresolvedCrossingCount < 0)
                throw new ArgumentOutOfRangeException(nameof(connectedComponentCount));
            WayOutcomes = Array.AsReadOnly(_wayOutcomes);
            Diagnostics = Array.AsReadOnly(_diagnostics);
            ClassMetrics = Array.AsReadOnly(_classMetrics);
            NodeDegrees = Array.AsReadOnly(_nodeDegrees);
            ConnectedComponentCount = connectedComponentCount;
            BoundaryCrossingCount = boundaryCrossingCount;
            ProtectedNodeCount = protectedNodeCount;
            GradeSeparatedCrossingCount = gradeSeparatedCrossingCount;
            PotentialUnresolvedCrossingCount = potentialUnresolvedCrossingCount;
        }

        public IReadOnlyList<TransportGraphWayOutcome> WayOutcomes { get; }
        public IReadOnlyList<TransportGraphDiagnostic> Diagnostics { get; }
        public IReadOnlyList<TransportGraphClassMetric> ClassMetrics { get; }
        public IReadOnlyList<TransportGraphNodeDegreeMetric> NodeDegrees { get; }
        public int ConnectedComponentCount { get; }
        public int BoundaryCrossingCount { get; }
        public int ProtectedNodeCount { get; }
        public int GradeSeparatedCrossingCount { get; }
        public int PotentialUnresolvedCrossingCount { get; }
        public double SourceLengthMeters => _wayOutcomes.Sum(x => x.SourceLengthMeters);
        public double RepresentedLengthMeters => _wayOutcomes.Sum(x => x.RepresentedLengthMeters);
    }

    public sealed class CanonicalTransportGraph
    {
        private readonly TransportGraphNode[] _nodes;
        private readonly TransportGraphEdge[] _edges;
        private readonly TransportGraphRelationMapping[] _relations;
        private readonly Dictionary<string, TransportGraphNode> _nodeById;
        private readonly Dictionary<string, TransportGraphEdge> _edgeById;
        private readonly Dictionary<long, IReadOnlyList<TransportGraphEdge>> _edgesBySourceWay;

        public CanonicalTransportGraph(
            string coordinateContextMetadata,
            IEnumerable<TransportGraphNode> nodes,
            IEnumerable<TransportGraphEdge> edges,
            IEnumerable<TransportGraphRelationMapping> relations,
            TransportGraphCompilationReport report)
        {
            if (string.IsNullOrWhiteSpace(coordinateContextMetadata)) throw new ArgumentException("Coordinate-context metadata is required.", nameof(coordinateContextMetadata));
            CoordinateContextMetadata = coordinateContextMetadata;
            _nodes = (nodes ?? throw new ArgumentNullException(nameof(nodes))).OrderBy(x => x.StableId, StringComparer.Ordinal).ToArray();
            _edges = (edges ?? throw new ArgumentNullException(nameof(edges))).OrderBy(x => x.StableId, StringComparer.Ordinal).ToArray();
            _relations = (relations ?? throw new ArgumentNullException(nameof(relations))).OrderBy(x => x.SourceRelationId).ToArray();
            // Preserve the historical constructor/validator boundary: malformed
            // synthetic graphs may contain duplicates so the validator can
            // report them. Valid production graphs still have one entry per ID.
            _nodeById = _nodes.GroupBy(x => x.StableId, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            _edgeById = _edges.GroupBy(x => x.StableId, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            _edgesBySourceWay = _edges.GroupBy(x => x.SourceWayId).ToDictionary(
                x => x.Key,
                x => (IReadOnlyList<TransportGraphEdge>)Array.AsReadOnly(x.OrderBy(e => e.SplitOrdinal).ThenBy(e => e.StableId, StringComparer.Ordinal).ToArray()));
            Nodes = Array.AsReadOnly(_nodes);
            Edges = Array.AsReadOnly(_edges);
            Relations = Array.AsReadOnly(_relations);
            Report = report ?? throw new ArgumentNullException(nameof(report));
        }

        public string CoordinateContextMetadata { get; }
        public IReadOnlyList<TransportGraphNode> Nodes { get; }
        public IReadOnlyList<TransportGraphEdge> Edges { get; }
        public IReadOnlyList<TransportGraphRelationMapping> Relations { get; }
        public TransportGraphCompilationReport Report { get; }

        public TransportGraphNode GetNode(string stableId)
        {
            if (!_nodeById.TryGetValue(stableId ?? string.Empty, out TransportGraphNode? node)) throw new KeyNotFoundException("Transport graph node not found: " + stableId);
            return node;
        }

        public TransportGraphEdge GetEdge(string stableId)
        {
            if (!_edgeById.TryGetValue(stableId ?? string.Empty, out TransportGraphEdge? edge)) throw new KeyNotFoundException("Transport graph edge not found: " + stableId);
            return edge;
        }

        public IReadOnlyList<TransportGraphEdge> GetEdgesForSourceWay(long sourceWayId)
        {
            return _edgesBySourceWay.TryGetValue(sourceWayId, out IReadOnlyList<TransportGraphEdge>? edges) ? edges : Array.Empty<TransportGraphEdge>();
        }

        public string ToCanonicalMetadata()
        {
            StringBuilder b = new StringBuilder();
            b.Append("transportGraph.schema=transport-graph/1\n");
            b.Append("coordinateContext=").Append(TransportGraphNode.Escape(CoordinateContextMetadata)).Append('\n');
            foreach (TransportGraphNode node in _nodes) b.Append(node.CanonicalMetadata()).Append('\n');
            foreach (TransportGraphEdge edge in _edges) b.Append(edge.CanonicalMetadata()).Append('\n');
            foreach (TransportGraphRelationMapping relation in _relations)
            {
                b.Append("relation|").Append(relation.SourceRelationId.ToString(CultureInfo.InvariantCulture))
                    .Append('|').Append(TransportGraphNode.Escape(relation.RelationType))
                    .Append('|').Append(TransportGraphNode.Escape(relation.Restriction))
                    .Append('|').Append(TransportGraphNode.Escape(relation.Route)).Append('\n');
                foreach (TransportGraphRelationMemberMapping member in relation.OrderedMembers)
                {
                    b.Append("member|").Append(relation.SourceRelationId.ToString(CultureInfo.InvariantCulture))
                        .Append('|').Append(member.MemberOrdinal.ToString(CultureInfo.InvariantCulture))
                        .Append('|').Append((int)member.MemberType)
                        .Append('|').Append(member.SourceReference.ToString(CultureInfo.InvariantCulture))
                        .Append('|').Append(TransportGraphNode.Escape(member.Role))
                        .Append('|').Append(member.LocallyResolved ? "1" : "0")
                        .Append('|').Append(string.Join(",", member.GraphNodeIds))
                        .Append('|').Append(string.Join(",", member.GraphEdgeIds)).Append('\n');
                }
            }
            foreach (TransportGraphWayOutcome outcome in Report.WayOutcomes)
            {
                b.Append("outcome|").Append(outcome.SourceWayId.ToString(CultureInfo.InvariantCulture))
                    .Append('|').Append((int)outcome.Outcome)
                    .Append('|').Append(TransportGraphNode.Escape(outcome.Reason))
                    .Append('|').Append(LegacyGraphNumber.Format(outcome.SourceLengthMeters))
                    .Append('|').Append(LegacyGraphNumber.Format(outcome.RepresentedLengthMeters))
                    .Append('|').Append(string.Join(",", outcome.GraphEdgeIds)).Append('\n');
            }
            foreach (TransportGraphDiagnostic diagnostic in Report.Diagnostics)
            {
                b.Append("diagnostic|").Append((int)diagnostic.Severity)
                    .Append('|').Append(TransportGraphNode.Escape(diagnostic.Code))
                    .Append('|').Append(TransportGraphNode.Escape(diagnostic.SourceStableId))
                    .Append('|').Append(TransportGraphNode.Escape(diagnostic.Message)).Append('\n');
            }
            return b.ToString();
        }
    }
}
