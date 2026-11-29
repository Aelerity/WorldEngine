using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Transport.Topology
{
    public enum TransportGraphValidationFailureKind
    {
        DuplicateNodeId = 0,
        DuplicateEdgeId = 1,
        MissingEndpoint = 2,
        InvalidGeometry = 3,
        EndpointGeometryMismatch = 4,
        MissingSourceLineage = 5,
        InvalidBoundaryNode = 6,
        ZeroLengthEdge = 7,
        GradeMerge = 8,
        TopologyMerge = 9,
        MissingProtectedNode = 10,
        InvalidCompilationOutcome = 11,
        InvalidRelationMapping = 12,
        MetricMismatch = 13,
        CoordinateContextMismatch = 14
    }

    public sealed class TransportGraphValidationException : InvalidOperationException
    {
        public TransportGraphValidationException(TransportGraphValidationFailureKind failureKind, string message)
            : base(message)
        {
            FailureKind = failureKind;
        }

        public TransportGraphValidationFailureKind FailureKind { get; }
    }

    public static class TransportTopologyValidator
    {
        private const double EndpointToleranceMeters = 1e-6d;
        private const double BoundaryToleranceMeters = 1e-5d;
        private const double LengthToleranceMeters = 1e-7d;

        public static void Validate(CanonicalTransportGraph graph, MapCoordinateContext context)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (!StringComparer.Ordinal.Equals(graph.CoordinateContextMetadata, context.ToCanonicalMetadata()))
                throw Fail(TransportGraphValidationFailureKind.CoordinateContextMismatch, "Transport graph coordinate-context metadata does not match the supplied canonical MapCoordinateContext.");

            EnsureUnique(graph.Nodes.Select(x => x.StableId), TransportGraphValidationFailureKind.DuplicateNodeId, "graph node");
            EnsureUnique(graph.Edges.Select(x => x.StableId), TransportGraphValidationFailureKind.DuplicateEdgeId, "graph edge");

            Dictionary<string, TransportGraphNode> nodes = graph.Nodes.ToDictionary(x => x.StableId, StringComparer.Ordinal);
            Dictionary<string, List<TransportGraphEdge>> incident = graph.Nodes.ToDictionary(x => x.StableId, _ => new List<TransportGraphEdge>(), StringComparer.Ordinal);
            foreach (TransportGraphEdge edge in graph.Edges)
            {
                TransportGraphNode? from;
                TransportGraphNode? to;
                if (!nodes.TryGetValue(edge.FromNodeId, out from) || from == null || !nodes.TryGetValue(edge.ToNodeId, out to) || to == null)
                    throw Fail(TransportGraphValidationFailureKind.MissingEndpoint, "Graph edge references a nonexistent endpoint: " + edge.StableId + ".");
                if (edge.SourceWayId <= 0)
                    throw Fail(TransportGraphValidationFailureKind.MissingSourceLineage, "Graph edge has no valid source-way lineage: " + edge.StableId + ".");
                if (edge.Shape.Count < 2)
                    throw Fail(TransportGraphValidationFailureKind.InvalidGeometry, "Graph edge shape must contain at least two points: " + edge.StableId + ".");
                if (Distance(edge.Shape[0].Coordinate, from.Coordinate) > EndpointToleranceMeters
                    || Distance(edge.Shape[edge.Shape.Count - 1].Coordinate, to.Coordinate) > EndpointToleranceMeters)
                    throw Fail(TransportGraphValidationFailureKind.EndpointGeometryMismatch, "Graph edge geometry does not terminate at its graph endpoints: " + edge.StableId + ".");
                double length = 0d;
                for (int i = 0; i < edge.Shape.Count; i++)
                {
                    TransportGraphShapePoint point = edge.Shape[i];
                    if (!Finite(point.Coordinate.X) || !Finite(point.Coordinate.Z))
                        throw Fail(TransportGraphValidationFailureKind.InvalidGeometry, "Graph edge contains a non-finite shape coordinate: " + edge.StableId + ".");
                    if (i > 0) length += Distance(edge.Shape[i - 1].Coordinate, point.Coordinate);
                }
                if (length <= LengthToleranceMeters)
                    throw Fail(TransportGraphValidationFailureKind.ZeroLengthEdge, "Graph edge has zero effective length: " + edge.StableId + ".");
                incident[from.StableId].Add(edge);
                incident[to.StableId].Add(edge);
            }

            foreach (TransportGraphNode node in graph.Nodes)
            {
                if (!Finite(node.Coordinate.X) || !Finite(node.Coordinate.Z))
                    throw Fail(TransportGraphValidationFailureKind.InvalidGeometry, "Graph node contains a non-finite coordinate: " + node.StableId + ".");
                if (!node.IsProtected)
                    throw Fail(TransportGraphValidationFailureKind.MissingProtectedNode, "Every 13A graph node must be topology-protected: " + node.StableId + ".");
                if (node.SourceNodeId.HasValue)
                {
                    string expectedPhysicalId = "osm:node:" + node.SourceNodeId.Value.ToString(CultureInfo.InvariantCulture);
                    if (!StringComparer.Ordinal.Equals(node.PhysicalNodeId, expectedPhysicalId))
                        throw Fail(TransportGraphValidationFailureKind.TopologyMerge, "Source-backed graph node has invalid physical source identity: " + node.StableId + ".");
                }
                if (node.IsBoundary) ValidateBoundaryNode(node, context);
                ValidateIncidentGrade(node, incident[node.StableId]);
            }

            ValidateOutcomes(graph);
            ValidateRelations(graph);
            ValidateMetrics(graph, incident);
        }

        private static void ValidateBoundaryNode(TransportGraphNode node, MapCoordinateContext context)
        {
            Cs2HorizontalCoordinate cs2 = context.LocalToCS2(node.Coordinate);
            double x = cs2.X / context.HorizontalScale;
            double z = cs2.Z / context.HorizontalScale;
            double halfWidth = context.RealWorldWidthMeters * 0.5d;
            double halfHeight = context.RealWorldHeightMeters * 0.5d;
            bool correct = node.BoundarySide == TransportGraphBoundarySide.West ? Math.Abs(x + halfWidth) <= BoundaryToleranceMeters
                : node.BoundarySide == TransportGraphBoundarySide.East ? Math.Abs(x - halfWidth) <= BoundaryToleranceMeters
                : node.BoundarySide == TransportGraphBoundarySide.South ? Math.Abs(z + halfHeight) <= BoundaryToleranceMeters
                : node.BoundarySide == TransportGraphBoundarySide.North && Math.Abs(z - halfHeight) <= BoundaryToleranceMeters;
            if (!correct)
                throw Fail(TransportGraphValidationFailureKind.InvalidBoundaryNode, "Boundary graph node is not on its declared canonical map edge: " + node.StableId + ".");
            if ((node.ProtectedReasons & (ProtectedNodeReason.BoundaryCrossing | ProtectedNodeReason.OutsideConnectionCandidate))
                != (ProtectedNodeReason.BoundaryCrossing | ProtectedNodeReason.OutsideConnectionCandidate))
                throw Fail(TransportGraphValidationFailureKind.MissingProtectedNode, "Boundary graph node lacks required boundary/outside-candidate protection: " + node.StableId + ".");
        }

        private static void ValidateIncidentGrade(TransportGraphNode node, IReadOnlyList<TransportGraphEdge> edges)
        {
            TransportGraphEdge[] familyEdges = edges.Where(x => x.NetworkFamily == node.NetworkFamily).ToArray();
            for (int i = 0; i < familyEdges.Length; i++)
            {
                for (int j = i + 1; j < familyEdges.Length; j++)
                {
                    TransportGraphEdge a = familyEdges[i];
                    TransportGraphEdge b = familyEdges[j];
                    if (a.IsBridge != b.IsBridge && (node.ProtectedReasons & ProtectedNodeReason.BridgeTransition) == 0)
                        throw Fail(TransportGraphValidationFailureKind.GradeMerge, "Bridge/surface transition lacks explicit protected-node evidence: " + node.StableId + ".");
                    if (a.IsTunnel != b.IsTunnel && (node.ProtectedReasons & ProtectedNodeReason.TunnelTransition) == 0)
                        throw Fail(TransportGraphValidationFailureKind.GradeMerge, "Tunnel/surface transition lacks explicit protected-node evidence: " + node.StableId + ".");
                    if ((a.Layer ?? 0) != (b.Layer ?? 0) && (node.ProtectedReasons & ProtectedNodeReason.LayerTransition) == 0)
                        throw Fail(TransportGraphValidationFailureKind.GradeMerge, "Layer transition lacks explicit protected-node evidence: " + node.StableId + ".");
                    bool coveredDiffers = EffectiveCovered(a.Covered) != EffectiveCovered(b.Covered);
                    bool locationDiffers = !StringComparer.OrdinalIgnoreCase.Equals(EffectiveLocation(a.Location), EffectiveLocation(b.Location));
                    if ((coveredDiffers || locationDiffers) && (node.ProtectedReasons & ProtectedNodeReason.GradeSemanticTransition) == 0)
                        throw Fail(TransportGraphValidationFailureKind.GradeMerge, "Covered/location grade transition lacks explicit protected-node evidence: " + node.StableId + ".");
                }
            }
        }

        private static bool EffectiveCovered(string value)
        {
            return value.Length != 0
                && !StringComparer.OrdinalIgnoreCase.Equals(value, "no")
                && !StringComparer.OrdinalIgnoreCase.Equals(value, "false")
                && !StringComparer.OrdinalIgnoreCase.Equals(value, "0");
        }

        private static string EffectiveLocation(string value)
        {
            return value.Length == 0 || StringComparer.OrdinalIgnoreCase.Equals(value, "surface")
                ? "surface"
                : value;
        }

        private static void ValidateOutcomes(CanonicalTransportGraph graph)
        {
            TransportGraphWayOutcome[] outcomes = graph.Report.WayOutcomes.ToArray();
            if (outcomes.Select(x => x.SourceWayId).Distinct().Count() != outcomes.Length)
                throw Fail(TransportGraphValidationFailureKind.InvalidCompilationOutcome, "A source way has multiple topology compilation outcomes.");
            Dictionary<long, TransportGraphWayOutcome> byWay = outcomes.ToDictionary(x => x.SourceWayId);
            foreach (TransportGraphEdge edge in graph.Edges)
            {
                TransportGraphWayOutcome? outcome;
                if (!byWay.TryGetValue(edge.SourceWayId, out outcome) || outcome == null || outcome.Outcome != TransportGraphCompilationOutcomeKind.Represented)
                    throw Fail(TransportGraphValidationFailureKind.InvalidCompilationOutcome, "Graph edge source way lacks a represented compilation outcome: " + edge.StableId + ".");
                if (!outcome.GraphEdgeIds.Contains(edge.StableId, StringComparer.Ordinal))
                    throw Fail(TransportGraphValidationFailureKind.InvalidCompilationOutcome, "Represented compilation outcome omits graph edge: " + edge.StableId + ".");
            }
            foreach (TransportGraphWayOutcome outcome in outcomes)
            {
                if (outcome.Outcome == TransportGraphCompilationOutcomeKind.Represented)
                {
                    if (outcome.GraphEdgeIds.Count == 0 || outcome.RepresentedLengthMeters <= 0d)
                        throw Fail(TransportGraphValidationFailureKind.InvalidCompilationOutcome, "Represented source way has no realized topology edge/length: " + outcome.SourceWayId.ToString(CultureInfo.InvariantCulture) + ".");
                }
                else if (outcome.GraphEdgeIds.Count != 0)
                    throw Fail(TransportGraphValidationFailureKind.InvalidCompilationOutcome, "Non-represented source way unexpectedly owns graph edges: " + outcome.SourceWayId.ToString(CultureInfo.InvariantCulture) + ".");
            }
        }

        private static void ValidateRelations(CanonicalTransportGraph graph)
        {
            if (graph.Relations.Select(x => x.SourceRelationId).Distinct().Count() != graph.Relations.Count)
                throw Fail(TransportGraphValidationFailureKind.InvalidRelationMapping, "Duplicate source relation mapping.");
            HashSet<string> nodeIds = new HashSet<string>(graph.Nodes.Select(x => x.StableId), StringComparer.Ordinal);
            HashSet<string> edgeIds = new HashSet<string>(graph.Edges.Select(x => x.StableId), StringComparer.Ordinal);
            foreach (TransportGraphRelationMapping relation in graph.Relations)
            {
                for (int i = 0; i < relation.OrderedMembers.Count; i++)
                {
                    TransportGraphRelationMemberMapping member = relation.OrderedMembers[i];
                    if (member.MemberOrdinal != i)
                        throw Fail(TransportGraphValidationFailureKind.InvalidRelationMapping, "Relation mapping lost member order.");
                    if (member.GraphNodeIds.Any(x => !nodeIds.Contains(x)) || member.GraphEdgeIds.Any(x => !edgeIds.Contains(x)))
                        throw Fail(TransportGraphValidationFailureKind.InvalidRelationMapping, "Relation mapping references nonexistent graph identity.");
                    if (!member.LocallyResolved && (member.GraphNodeIds.Count != 0 || member.GraphEdgeIds.Count != 0))
                        throw Fail(TransportGraphValidationFailureKind.InvalidRelationMapping, "Unresolved external relation member fabricated local graph identity.");
                }
            }
        }

        private static void ValidateMetrics(CanonicalTransportGraph graph, IReadOnlyDictionary<string, List<TransportGraphEdge>> incident)
        {
            Dictionary<string, int> actualDegree = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (TransportGraphNode node in graph.Nodes) actualDegree[node.StableId] = 0;
            foreach (TransportGraphEdge edge in graph.Edges)
            {
                if (StringComparer.Ordinal.Equals(edge.FromNodeId, edge.ToNodeId)) actualDegree[edge.FromNodeId] += 2;
                else
                {
                    actualDegree[edge.FromNodeId]++;
                    actualDegree[edge.ToNodeId]++;
                }
            }
            Dictionary<string, int> reported = graph.Report.NodeDegrees.ToDictionary(x => x.NodeId, x => x.Degree, StringComparer.Ordinal);
            if (reported.Count != actualDegree.Count || actualDegree.Any(x => !reported.ContainsKey(x.Key) || reported[x.Key] != x.Value))
                throw Fail(TransportGraphValidationFailureKind.MetricMismatch, "Node-degree metrics do not match canonical graph topology.");

            int boundaryCount = graph.Nodes.Count(x => x.IsBoundary);
            int protectedCount = graph.Nodes.Count(x => x.IsProtected);
            if (graph.Report.BoundaryCrossingCount != boundaryCount || graph.Report.ProtectedNodeCount != protectedCount)
                throw Fail(TransportGraphValidationFailureKind.MetricMismatch, "Boundary/protected-node report metrics do not match canonical graph.");

            int componentCount = CountConnectedComponents(graph.Nodes, graph.Edges);
            if (graph.Report.ConnectedComponentCount != componentCount)
                throw Fail(TransportGraphValidationFailureKind.MetricMismatch, "Connected-component report metric does not match canonical graph topology.");

            double sourceByOutcomes = graph.Report.WayOutcomes.Sum(x => x.SourceLengthMeters);
            double sourceByClasses = graph.Report.ClassMetrics.Sum(x => x.SourceLengthMeters);
            if (Math.Abs(sourceByOutcomes - sourceByClasses) > 1e-5d * Math.Max(1d, sourceByOutcomes))
                throw Fail(TransportGraphValidationFailureKind.MetricMismatch, "Source-length class metrics do not reconcile with source-way outcomes.");

            double representedByOutcomes = graph.Report.WayOutcomes.Sum(x => x.RepresentedLengthMeters);
            double representedByClasses = graph.Report.ClassMetrics.Sum(x => x.RepresentedLengthMeters);
            if (Math.Abs(representedByOutcomes - representedByClasses) > 1e-5d * Math.Max(1d, representedByOutcomes))
                throw Fail(TransportGraphValidationFailureKind.MetricMismatch, "Represented-length class metrics do not reconcile with source-way outcomes.");
        }

        private static int CountConnectedComponents(IReadOnlyList<TransportGraphNode> nodes, IReadOnlyList<TransportGraphEdge> edges)
        {
            Dictionary<string, List<string>> adjacency = nodes.ToDictionary(x => x.StableId, _ => new List<string>(), StringComparer.Ordinal);
            foreach (TransportGraphEdge edge in edges)
            {
                if (!adjacency.ContainsKey(edge.FromNodeId) || !adjacency.ContainsKey(edge.ToNodeId)) continue;
                adjacency[edge.FromNodeId].Add(edge.ToNodeId);
                adjacency[edge.ToNodeId].Add(edge.FromNodeId);
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            int components = 0;
            foreach (TransportGraphNode node in nodes.OrderBy(x => x.StableId, StringComparer.Ordinal))
            {
                if (!seen.Add(node.StableId)) continue;
                components++;
                Queue<string> queue = new Queue<string>();
                queue.Enqueue(node.StableId);
                while (queue.Count != 0)
                {
                    string current = queue.Dequeue();
                    foreach (string next in adjacency[current].OrderBy(x => x, StringComparer.Ordinal))
                    {
                        if (seen.Add(next)) queue.Enqueue(next);
                    }
                }
            }
            return components;
        }

        private static void EnsureUnique(IEnumerable<string> values, TransportGraphValidationFailureKind kind, string label)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string value in values)
            {
                if (!seen.Add(value)) throw Fail(kind, "Duplicate " + label + " stable ID: " + value + ".");
            }
        }

        private static double Distance(LocalCoordinate a, LocalCoordinate b)
        {
            double dx = a.X - b.X;
            double dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private static TransportGraphValidationException Fail(TransportGraphValidationFailureKind kind, string message)
        {
            return new TransportGraphValidationException(kind, message);
        }
    }
}
