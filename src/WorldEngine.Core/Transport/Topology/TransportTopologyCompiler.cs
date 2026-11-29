using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Transport.Topology
{
    public enum TransportTopologyCompilationFailureKind
    {
        InvalidSourceGeometry = 0,
        ContradictoryGradeTopology = 1,
        UnresolvedCriticalRestriction = 2,
        UnsupportedTransportFamily = 3,
        BoundaryClipFailure = 4
    }

    public sealed class TransportTopologyCompilationException : InvalidOperationException
    {
        public TransportTopologyCompilationException(TransportTopologyCompilationFailureKind failureKind, string message)
            : base(message)
        {
            FailureKind = failureKind;
        }

        public TransportTopologyCompilationFailureKind FailureKind { get; }
    }

    /// <summary>
    /// Game-independent source-topology compiler. It preserves source geometry and
    /// source IDs, derives connectivity only from OSM identity + compatible grade
    /// semantics, and clips to the exact canonical MapCoordinateContext footprint.
    /// It intentionally performs no snapping, simplification, fitting, or CS2 work.
    /// </summary>
    public sealed class TransportTopologyCompiler
    {
        private const double GeometryToleranceMeters = 1e-7d;
        private const double BoundaryToleranceMeters = 1e-6d;
        private const double CrossingGridMeters = 256d;

        public CanonicalTransportGraph Compile(TransportDataset source, MapCoordinateContext context)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (context == null) throw new ArgumentNullException(nameof(context));

            var tstep0 = WorldEngine.Core.Import.PlanTiming.Time("Topology", "reasons and ways");
            Dictionary<long, TransportNode> sourceNodes = source.Nodes.ToDictionary(x => x.OsmNodeId);
            Dictionary<long, TransportWay> ways = source.Ways.ToDictionary(x => x.OsmWayId);
            Dictionary<long, List<TransportWay>> incident = BuildIncidentWays(source.Ways);
            Dictionary<long, ProtectedNodeReason> reasons = BuildProtectedReasons(source, incident, ways);
            ValidateSharedGradeTopology(incident, reasons);

            Dictionary<long, long[]> relationIdsByWay = BuildRelationIdsByWay(source.Relations);
            Dictionary<string, TransportGraphNode> graphNodes = new Dictionary<string, TransportGraphNode>(StringComparer.Ordinal);
            List<TransportGraphEdge> graphEdges = new List<TransportGraphEdge>();
            List<TransportGraphWayOutcome> outcomes = new List<TransportGraphWayOutcome>();
            List<TransportGraphDiagnostic> diagnostics = new List<TransportGraphDiagnostic>();
            Dictionary<string, LengthAccumulator> classLengths = new Dictionary<string, LengthAccumulator>(StringComparer.Ordinal);

            foreach (TransportWay way in source.Ways.OrderBy(x => x.OsmWayId))
            {
                ValidateWaySemantics(way);
                TransportGraphNetworkFamily family = ResolveFamily(way);
                int repeatedConsecutiveReferences = CountRepeatedConsecutiveReferences(way.OrderedNodeIds);
                if (repeatedConsecutiveReferences > 0)
                {
                    diagnostics.Add(new TransportGraphDiagnostic(
                        TransportGraphDiagnosticSeverity.Info,
                        "repeated-source-node-reference-normalized",
                        "osm:way:" + way.OsmWayId.ToString(CultureInfo.InvariantCulture),
                        "Source way contains " + repeatedConsecutiveReferences.ToString(CultureInfo.InvariantCulture)
                            + " repeated consecutive reference(s) to the same OSM node; 13A preserves the source identity and order semantics while omitting zero-length duplicate geometry occurrences from graph edges."));
                }
                ProjectedWay projected = ProjectWay(way, sourceNodes, context);
                if (projected.DistinctCoordinateCount < 2 || projected.SourceLengthMeters <= GeometryToleranceMeters)
                    throw Fail(TransportTopologyCompilationFailureKind.InvalidSourceGeometry,
                        "Represented source way " + way.OsmWayId.ToString(CultureInfo.InvariantCulture) + " has fewer than two distinct projected points.");

                List<ClippedRun> runs = ClipWay(projected, context);
                List<string> edgeIds = new List<string>();
                double representedLength = 0d;
                int splitOrdinal = 0;
                foreach (ClippedRun run in runs)
                {
                    if (run.Points.Count < 2) continue;
                    List<int> splitIndices = SplitIndices(run, reasons);
                    for (int splitIndex = 0; splitIndex < splitIndices.Count - 1; splitIndex++)
                    {
                        int startIndex = splitIndices[splitIndex];
                        int endIndex = splitIndices[splitIndex + 1];
                        if (endIndex <= startIndex) continue;
                        ClipPoint start = run.Points[startIndex];
                        ClipPoint end = run.Points[endIndex];
                        TransportGraphNode fromNode = GetOrCreateGraphNode(graphNodes, start, way, family, incident, reasons, context);
                        TransportGraphNode toNode = GetOrCreateGraphNode(graphNodes, end, way, family, incident, reasons, context);
                        TransportGraphShapePoint[] shape = run.Points.Skip(startIndex).Take(endIndex - startIndex + 1).Select(ToShapePoint).ToArray();
                        double length = PolylineLength(shape);
                        if (length <= GeometryToleranceMeters) continue;

                        string edgeId = "osm:way:" + way.OsmWayId.ToString(CultureInfo.InvariantCulture)
                            + ":part:" + splitOrdinal.ToString("D6", CultureInfo.InvariantCulture);
                        int startOrdinal = start.SourceNodeOrdinal >= 0 ? start.SourceNodeOrdinal : start.SourceSegmentIndex;
                        int endOrdinal = end.SourceNodeOrdinal >= 0 ? end.SourceNodeOrdinal : end.SourceSegmentIndex + 1;
                        string classification = Classification(way);
                        string location = TagValue(way.Tags, "location");
                        long[]? relationIds;
                        if (!relationIdsByWay.TryGetValue(way.OsmWayId, out relationIds) || relationIds == null) relationIds = Array.Empty<long>();
                        TransportGraphEdge edge = new TransportGraphEdge(
                            edgeId,
                            fromNode.StableId,
                            toNode.StableId,
                            shape,
                            way.OsmWayId,
                            splitOrdinal,
                            Math.Min(startOrdinal, endOrdinal),
                            Math.Max(startOrdinal, endOrdinal),
                            family,
                            way.Semantics.Modes,
                            way.Semantics.Oneway,
                            classification,
                            way.Semantics.IsBridge,
                            way.Semantics.IsTunnel,
                            way.Semantics.Layer,
                            way.Semantics.LayerRaw.Length != 0,
                            way.Semantics.Covered,
                            location,
                            way.Semantics.Name,
                            way.Semantics.Reference,
                            run.BoundaryClipped,
                            relationIds);
                        graphEdges.Add(edge);
                        edgeIds.Add(edge.StableId);
                        representedLength += length;
                        splitOrdinal++;
                    }
                }

                LengthAccumulator metric = GetLength(classLengths, Classification(way));
                metric.Source += projected.SourceLengthMeters;
                metric.Represented += representedLength;

                if (edgeIds.Count == 0)
                {
                    outcomes.Add(new TransportGraphWayOutcome(
                        way.OsmWayId,
                        TransportGraphCompilationOutcomeKind.OutsideAreaOfInterest,
                        "source-way-outside-area-of-interest",
                        projected.SourceLengthMeters,
                        0d,
                        Array.Empty<string>()));
                }
                else
                {
                    outcomes.Add(new TransportGraphWayOutcome(
                        way.OsmWayId,
                        TransportGraphCompilationOutcomeKind.Represented,
                        representedLength + BoundaryToleranceMeters < projected.SourceLengthMeters ? "represented-with-boundary-clipping" : "represented-full-source-geometry",
                        projected.SourceLengthMeters,
                        representedLength,
                        edgeIds));
                }
            }

            foreach (TransportSourceDisposition disposition in source.Dispositions
                .Where(x => x.ElementType == TransportSourceElementType.Way && x.Disposition == TransportSourceDispositionKind.SkippedByPolicy)
                .OrderBy(x => x.SourceId))
            {
                if (ways.ContainsKey(disposition.SourceId)) continue;
                outcomes.Add(new TransportGraphWayOutcome(
                    disposition.SourceId,
                    TransportGraphCompilationOutcomeKind.SkippedBySourcePolicy,
                    disposition.Reason,
                    0d,
                    0d,
                    Array.Empty<string>()));
            }

            tstep0.Dispose();
            TransportGraphEdge[] orderedEdges = graphEdges.OrderBy(x => x.StableId, StringComparer.Ordinal).ToArray();
            TransportGraphNode[] orderedNodes = graphNodes.Values.OrderBy(x => x.StableId, StringComparer.Ordinal).ToArray();
            List<TransportGraphRelationMapping> relationMappings = BuildRelationMappings(source, orderedNodes, orderedEdges);

            var tstep = WorldEngine.Core.Import.PlanTiming.Time("Topology", "crossings");
            CrossingCounts crossingCounts = DetectCrossings(orderedEdges, diagnostics);
            tstep.Dispose();
            tstep = WorldEngine.Core.Import.PlanTiming.Time("Topology", "degrees and components");
            TransportGraphNodeDegreeMetric[] nodeDegrees = ComputeDegrees(orderedNodes, orderedEdges);
            int components = CountConnectedComponents(orderedNodes, orderedEdges);
            tstep.Dispose();
            TransportGraphCompilationReport report = new TransportGraphCompilationReport(
                outcomes,
                diagnostics,
                classLengths.Select(x => new TransportGraphClassMetric(x.Key, x.Value.Source, x.Value.Represented)),
                nodeDegrees,
                components,
                orderedNodes.Count(x => x.IsBoundary),
                orderedNodes.Count(x => x.IsProtected),
                crossingCounts.GradeSeparated,
                crossingCounts.PotentialUnresolved);

            CanonicalTransportGraph graph = new CanonicalTransportGraph(
                context.ToCanonicalMetadata(),
                orderedNodes,
                orderedEdges,
                relationMappings,
                report);
            using (WorldEngine.Core.Import.PlanTiming.Time("Topology", "validate"))
                TransportTopologyValidator.Validate(graph, context);
            return graph;
        }

        private static Dictionary<long, List<TransportWay>> BuildIncidentWays(IReadOnlyList<TransportWay> ways)
        {
            Dictionary<long, List<TransportWay>> result = new Dictionary<long, List<TransportWay>>();
            foreach (TransportWay way in ways.OrderBy(x => x.OsmWayId))
            {
                foreach (long nodeId in way.OrderedNodeIds.Distinct())
                {
                    List<TransportWay>? list;
                    if (!result.TryGetValue(nodeId, out list) || list == null)
                    {
                        list = new List<TransportWay>();
                        result[nodeId] = list;
                    }
                    list.Add(way);
                }
            }
            foreach (List<TransportWay> list in result.Values) list.Sort((a, b) => a.OsmWayId.CompareTo(b.OsmWayId));
            return result;
        }

        private static Dictionary<long, ProtectedNodeReason> BuildProtectedReasons(
            TransportDataset source,
            IReadOnlyDictionary<long, List<TransportWay>> incident,
            IReadOnlyDictionary<long, TransportWay> ways)
        {
            Dictionary<long, ProtectedNodeReason> result = new Dictionary<long, ProtectedNodeReason>();
            HashSet<long> sourceNodeIds = new HashSet<long>(source.Nodes.Select(x => x.OsmNodeId));
            foreach (TransportWay way in source.Ways)
            {
                AddReason(result, way.OrderedNodeIds[0], ProtectedNodeReason.WayEndpoint);
                AddReason(result, way.OrderedNodeIds[way.OrderedNodeIds.Count - 1], ProtectedNodeReason.WayEndpoint);

                foreach (IGrouping<long, int> repeated in way.OrderedNodeIds.Select((id, index) => new { id, index }).GroupBy(x => x.id, x => x.index).Where(x => x.Count() > 1))
                {
                    int[] indices = repeated.OrderBy(x => x).ToArray();
                    bool simpleClosedWayClosure = indices.Length == 2 && indices[0] == 0 && indices[1] == way.OrderedNodeIds.Count - 1;
                    bool consecutiveDuplicateRun = true;
                    for (int i = 1; i < indices.Length; i++)
                    {
                        if (indices[i] != indices[i - 1] + 1) { consecutiveDuplicateRun = false; break; }
                    }
                    if (!simpleClosedWayClosure && !consecutiveDuplicateRun)
                        AddReason(result, repeated.Key, ProtectedNodeReason.SharedSourceNode | ProtectedNodeReason.Intersection);
                }
            }

            foreach (KeyValuePair<long, List<TransportWay>> pair in incident.OrderBy(x => x.Key))
            {
                List<TransportWay> list = pair.Value;
                if (list.Count > 1)
                {
                    AddReason(result, pair.Key, ProtectedNodeReason.SharedSourceNode);
                    if (list.GroupBy(ResolveFamily).Any(g => g.Count() > 1)) AddReason(result, pair.Key, ProtectedNodeReason.Intersection);
                    if (list.Select(ResolveFamily).Distinct().Count() > 1) AddReason(result, pair.Key, ProtectedNodeReason.ModeTransition);
                    if (list.Any(x => x.Semantics.IsRoundabout) && list.Any(x => !x.Semantics.IsRoundabout)) AddReason(result, pair.Key, ProtectedNodeReason.RoundaboutConnector);
                    if (list.Select(x => x.Semantics.IsBridge).Distinct().Count() > 1) AddReason(result, pair.Key, ProtectedNodeReason.BridgeTransition);
                    if (list.Select(x => x.Semantics.IsTunnel).Distinct().Count() > 1) AddReason(result, pair.Key, ProtectedNodeReason.TunnelTransition);
                    if (list.Select(EffectiveLayer).Distinct().Count() > 1) AddReason(result, pair.Key, ProtectedNodeReason.LayerTransition);
                    if (list.Select(x => EffectiveCovered(x.Semantics.Covered)).Distinct().Count() > 1
                        || list.Select(x => EffectiveLocation(TagValue(x.Tags, "location"))).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                        AddReason(result, pair.Key, ProtectedNodeReason.GradeSemanticTransition);
                    if (list.Select(Classification).Distinct(StringComparer.Ordinal).Count() > 1) AddReason(result, pair.Key, ProtectedNodeReason.ClassificationTransition);
                    if (list.Select(NameRefKey).Distinct(StringComparer.Ordinal).Count() > 1) AddReason(result, pair.Key, ProtectedNodeReason.NameOrRefTransition);
                }
            }

            foreach (TransportNode node in source.Nodes)
            {
                string highway = TagValue(node.Tags, "highway");
                string railway = TagValue(node.Tags, "railway");
                if (StringComparer.OrdinalIgnoreCase.Equals(highway, "traffic_signals")
                    || StringComparer.OrdinalIgnoreCase.Equals(highway, "stop")
                    || StringComparer.OrdinalIgnoreCase.Equals(highway, "give_way")
                    || StringComparer.OrdinalIgnoreCase.Equals(highway, "crossing")
                    || StringComparer.OrdinalIgnoreCase.Equals(railway, "level_crossing")
                    || StringComparer.OrdinalIgnoreCase.Equals(railway, "crossing"))
                    AddReason(result, node.OsmNodeId, ProtectedNodeReason.SourceControl);
                if (StringComparer.OrdinalIgnoreCase.Equals(railway, "level_crossing") || StringComparer.OrdinalIgnoreCase.Equals(railway, "crossing"))
                    AddReason(result, node.OsmNodeId, ProtectedNodeReason.RailwayCrossing);
            }

            foreach (TransportRelation relation in source.Relations.OrderBy(x => x.OsmRelationId))
            {
                for (int i = 0; i < relation.OrderedMembers.Count; i++)
                {
                    TransportRelationMember member = relation.OrderedMembers[i];
                    if (relation.Semantics.IsRestriction)
                    {
                        if (member.MemberType == TransportRelationMemberType.Node && StringComparer.OrdinalIgnoreCase.Equals(member.Role, "via"))
                        {
                            if (!sourceNodeIds.Contains(member.Reference))
                                throw Fail(TransportTopologyCompilationFailureKind.UnresolvedCriticalRestriction,
                                    "Restriction relation " + relation.OsmRelationId.ToString(CultureInfo.InvariantCulture) + " has unresolved local via-node " + member.Reference.ToString(CultureInfo.InvariantCulture) + ".");
                            AddReason(result, member.Reference, ProtectedNodeReason.RestrictionVia | ProtectedNodeReason.RelationAnchor);
                        }
                        else if (member.MemberType == TransportRelationMemberType.Way)
                        {
                            TransportWay? localWay;
                            if (!ways.TryGetValue(member.Reference, out localWay) || localWay == null)
                            {
                                if (StringComparer.OrdinalIgnoreCase.Equals(member.Role, "from")
                                    || StringComparer.OrdinalIgnoreCase.Equals(member.Role, "to")
                                    || StringComparer.OrdinalIgnoreCase.Equals(member.Role, "via"))
                                    throw Fail(TransportTopologyCompilationFailureKind.UnresolvedCriticalRestriction,
                                        "Restriction relation " + relation.OsmRelationId.ToString(CultureInfo.InvariantCulture) + " has unresolved local " + member.Role + "-way " + member.Reference.ToString(CultureInfo.InvariantCulture) + ".");
                                continue;
                            }
                            AddReason(result, localWay.OrderedNodeIds[0], ProtectedNodeReason.RelationAnchor | (StringComparer.OrdinalIgnoreCase.Equals(member.Role, "via") ? ProtectedNodeReason.RestrictionVia : ProtectedNodeReason.None));
                            AddReason(result, localWay.OrderedNodeIds[localWay.OrderedNodeIds.Count - 1], ProtectedNodeReason.RelationAnchor | (StringComparer.OrdinalIgnoreCase.Equals(member.Role, "via") ? ProtectedNodeReason.RestrictionVia : ProtectedNodeReason.None));
                        }
                    }
                    else if (relation.Semantics.IsRoute && member.MemberType == TransportRelationMemberType.Way)
                    {
                        TransportWay? localWay;
                        if (ways.TryGetValue(member.Reference, out localWay) && localWay != null)
                        {
                            AddReason(result, localWay.OrderedNodeIds[0], ProtectedNodeReason.RelationAnchor);
                            AddReason(result, localWay.OrderedNodeIds[localWay.OrderedNodeIds.Count - 1], ProtectedNodeReason.RelationAnchor);
                        }
                    }
                }
            }

            return result;
        }

        private static void ValidateSharedGradeTopology(
            IReadOnlyDictionary<long, List<TransportWay>> incident,
            IDictionary<long, ProtectedNodeReason> reasons)
        {
            foreach (KeyValuePair<long, List<TransportWay>> pair in incident.OrderBy(x => x.Key))
            {
                List<TransportWay> ways = pair.Value;
                for (int i = 0; i < ways.Count; i++)
                {
                    if (ways[i].Semantics.IsBridge && ways[i].Semantics.IsTunnel)
                        throw Fail(TransportTopologyCompilationFailureKind.ContradictoryGradeTopology,
                            "Source way " + ways[i].OsmWayId.ToString(CultureInfo.InvariantCulture) + " is simultaneously bridge and tunnel at shared topology node " + pair.Key.ToString(CultureInfo.InvariantCulture) + ".");
                    for (int j = i + 1; j < ways.Count; j++)
                    {
                        if (ResolveFamily(ways[i]) != ResolveFamily(ways[j])) continue;
                        bool endpointA = IsEndpoint(ways[i], pair.Key);
                        bool endpointB = IsEndpoint(ways[j], pair.Key);
                        if (ways[i].Semantics.IsBridge != ways[j].Semantics.IsBridge)
                        {
                            if (!endpointA && !endpointB
                                && !StringComparer.OrdinalIgnoreCase.Equals(Classification(ways[i]), Classification(ways[j])))
                                throw GradeConflict(pair.Key, ways[i], ways[j], "bridge/surface source topology crosses through a shared interior node on both ways");
                            AddReason(reasons, pair.Key, ProtectedNodeReason.BridgeTransition);
                        }
                        if (ways[i].Semantics.IsTunnel != ways[j].Semantics.IsTunnel)
                        {
                            if (!endpointA && !endpointB
                                && !StringComparer.OrdinalIgnoreCase.Equals(Classification(ways[i]), Classification(ways[j])))
                                throw GradeConflict(pair.Key, ways[i], ways[j], "tunnel/surface source topology crosses through a shared interior node on both ways");
                            AddReason(reasons, pair.Key, ProtectedNodeReason.TunnelTransition);
                        }
                        if ((ways[i].Semantics.IsBridge && ways[j].Semantics.IsTunnel) || (ways[i].Semantics.IsTunnel && ways[j].Semantics.IsBridge))
                        {
                            if (!endpointA || !endpointB)
                                throw GradeConflict(pair.Key, ways[i], ways[j], "bridge and tunnel semantics meet away from a shared source endpoint");
                            AddReason(reasons, pair.Key, ProtectedNodeReason.BridgeTransition | ProtectedNodeReason.TunnelTransition);
                        }
                        if (EffectiveLayer(ways[i]) != EffectiveLayer(ways[j]))
                        {
                            bool bothLayersExplicit = ways[i].Semantics.Layer.HasValue && ways[j].Semantics.Layer.HasValue;
                            // An exact shared OSM node is explicit source topology.
                            // Monaco contains pedestrian tunnel branches whose
                            // common interior node joins layer -2 to layer -1.
                            // Preserve that underground junction and protect it as
                            // a layer transition.  Continue to reject unrelated
                            // structural/surface grades meeting at two interiors.
                            bool sameStructuralGrade = (ways[i].Semantics.IsTunnel && ways[j].Semantics.IsTunnel)
                                || (ways[i].Semantics.IsBridge && ways[j].Semantics.IsBridge);
                            if (bothLayersExplicit && !endpointA && !endpointB && !sameStructuralGrade)
                                throw GradeConflict(pair.Key, ways[i], ways[j], "different layer semantics meet at an interior shared source node");
                            AddReason(reasons, pair.Key, ProtectedNodeReason.LayerTransition);
                        }

                        string locationA = EffectiveLocation(TagValue(ways[i].Tags, "location"));
                        string locationB = EffectiveLocation(TagValue(ways[j].Tags, "location"));
                        bool locationDiffers = !StringComparer.OrdinalIgnoreCase.Equals(locationA, locationB);
                        bool coveredDiffers = EffectiveCovered(ways[i].Semantics.Covered) != EffectiveCovered(ways[j].Semantics.Covered);
                        if (locationDiffers && !endpointA && !endpointB)
                            throw GradeConflict(pair.Key, ways[i], ways[j], "location grade semantics change at an interior shared source node");
                        if (locationDiffers || coveredDiffers)
                            AddReason(reasons, pair.Key, ProtectedNodeReason.GradeSemanticTransition);
                    }
                }
            }
        }

        private static TransportTopologyCompilationException GradeConflict(long nodeId, TransportWay a, TransportWay b, string reason)
        {
            return Fail(
                TransportTopologyCompilationFailureKind.ContradictoryGradeTopology,
                "Contradictory source topology at OSM node " + nodeId.ToString(CultureInfo.InvariantCulture)
                + " between ways " + a.OsmWayId.ToString(CultureInfo.InvariantCulture)
                + " and " + b.OsmWayId.ToString(CultureInfo.InvariantCulture) + ": " + reason + ".");
        }

        private static ProjectedWay ProjectWay(TransportWay way, IReadOnlyDictionary<long, TransportNode> sourceNodes, MapCoordinateContext context)
        {
            ProjectedVertex[] vertices = new ProjectedVertex[way.OrderedNodeIds.Count];
            int distinct = 0;
            LocalCoordinate? previousDistinct = null;
            double length = 0d;
            for (int i = 0; i < vertices.Length; i++)
            {
                long nodeId = way.OrderedNodeIds[i];
                TransportNode? sourceNode;
                if (!sourceNodes.TryGetValue(nodeId, out sourceNode) || sourceNode == null)
                    throw Fail(TransportTopologyCompilationFailureKind.InvalidSourceGeometry,
                        "Source way " + way.OsmWayId.ToString(CultureInfo.InvariantCulture) + " references missing node " + nodeId.ToString(CultureInfo.InvariantCulture) + ".");
                LocalCoordinate local = context.RealToLocal(sourceNode.Coordinate);
                MapPoint map = ToMapPoint(context, local);
                vertices[i] = new ProjectedVertex(nodeId, i, local, map);
                if (i > 0)
                {
                    double segmentLength = Distance(vertices[i - 1].Local, local);
                    if (segmentLength <= GeometryToleranceMeters && vertices[i - 1].NodeId != nodeId)
                        throw Fail(TransportTopologyCompilationFailureKind.InvalidSourceGeometry,
                            "Source way " + way.OsmWayId.ToString(CultureInfo.InvariantCulture)
                            + " contains distinct OSM nodes " + vertices[i - 1].NodeId.ToString(CultureInfo.InvariantCulture)
                            + " and " + nodeId.ToString(CultureInfo.InvariantCulture)
                            + " at the same canonical projected coordinate; 13A will not merge distinct source identities or create a zero-length topology edge.");
                    length += segmentLength;
                }
                if (!previousDistinct.HasValue || Distance(previousDistinct.Value, local) > GeometryToleranceMeters)
                {
                    distinct++;
                    previousDistinct = local;
                }
            }
            return new ProjectedWay(way, vertices, length, distinct);
        }

        private static List<ClippedRun> ClipWay(ProjectedWay way, MapCoordinateContext context)
        {
            double halfWidth = context.RealWorldWidthMeters * 0.5d;
            double halfHeight = context.RealWorldHeightMeters * 0.5d;
            List<ClippedRun> result = new List<ClippedRun>();
            ClippedRun? current = null;

            for (int segmentIndex = 0; segmentIndex < way.Vertices.Length - 1; segmentIndex++)
            {
                ProjectedVertex a = way.Vertices[segmentIndex];
                ProjectedVertex b = way.Vertices[segmentIndex + 1];
                double fullLength = Distance(a.Local, b.Local);
                if (fullLength <= GeometryToleranceMeters) continue;

                SegmentClip? clip = ClipSegment(a.Map, b.Map, halfWidth, halfHeight);
                if (!clip.HasValue)
                {
                    current = null;
                    continue;
                }

                SegmentClip c = clip.Value;
                LocalCoordinate clippedStart = Interpolate(a.Local, b.Local, c.T0);
                LocalCoordinate clippedEnd = Interpolate(a.Local, b.Local, c.T1);
                TransportGraphBoundarySide startSide = BoundarySide(c.StartMap, halfWidth, halfHeight);
                TransportGraphBoundarySide endSide = BoundarySide(c.EndMap, halfWidth, halfHeight);
                ClipPoint start = c.T0 <= GeometryToleranceMeters
                    ? new ClipPoint(a.NodeId, a.SourceOrdinal, segmentIndex, 0d, a.Local, startSide, startSide == TransportGraphBoundarySide.None ? TransportGraphBoundaryDirection.None : TransportGraphBoundaryDirection.Touching, false)
                    : new ClipPoint(null, -1, segmentIndex, c.T0, clippedStart, startSide, TransportGraphBoundaryDirection.Entering, true);
                ClipPoint end = c.T1 >= 1d - GeometryToleranceMeters
                    ? new ClipPoint(b.NodeId, b.SourceOrdinal, segmentIndex, 1d, b.Local, endSide, endSide == TransportGraphBoundarySide.None ? TransportGraphBoundaryDirection.None : TransportGraphBoundaryDirection.Touching, false)
                    : new ClipPoint(null, -1, segmentIndex, c.T1, clippedEnd, endSide, TransportGraphBoundaryDirection.Exiting, true);

                if (Distance(start.Local, end.Local) <= GeometryToleranceMeters)
                {
                    current = null;
                    continue;
                }

                bool startsNew = current == null || !SamePoint(current.Points[current.Points.Count - 1], start);
                if (startsNew)
                {
                    current = new ClippedRun();
                    result.Add(current);
                    current.Points.Add(start);
                }
                else if (current!.Points.Count == 0)
                {
                    current.Points.Add(start);
                }

                if (!SamePoint(current!.Points[current.Points.Count - 1], end)) current.Points.Add(end);
                if (start.IsSyntheticBoundary || end.IsSyntheticBoundary || start.BoundarySide != TransportGraphBoundarySide.None || end.BoundarySide != TransportGraphBoundarySide.None)
                    current.BoundaryClipped = true;

                if (c.T1 < 1d - GeometryToleranceMeters) current = null;
            }
            return result;
        }

        private static SegmentClip? ClipSegment(MapPoint a, MapPoint b, double halfWidth, double halfHeight)
        {
            double dx = b.X - a.X;
            double dz = b.Z - a.Z;
            double t0 = 0d;
            double t1 = 1d;
            if (!ClipTest(-dx, a.X + halfWidth, ref t0, ref t1)) return null;
            if (!ClipTest(dx, halfWidth - a.X, ref t0, ref t1)) return null;
            if (!ClipTest(-dz, a.Z + halfHeight, ref t0, ref t1)) return null;
            if (!ClipTest(dz, halfHeight - a.Z, ref t0, ref t1)) return null;
            if (t1 < t0) return null;
            MapPoint start = new MapPoint(a.X + dx * t0, a.Z + dz * t0);
            MapPoint end = new MapPoint(a.X + dx * t1, a.Z + dz * t1);
            return new SegmentClip(t0, t1, start, end);
        }

        private static bool ClipTest(double p, double q, ref double t0, ref double t1)
        {
            if (Math.Abs(p) <= 1e-15d) return q >= -BoundaryToleranceMeters;
            double r = q / p;
            if (p < 0d)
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

        private static List<int> SplitIndices(ClippedRun run, IReadOnlyDictionary<long, ProtectedNodeReason> reasons)
        {
            List<int> result = new List<int> { 0 };
            for (int i = 1; i < run.Points.Count - 1; i++)
            {
                ClipPoint p = run.Points[i];
                ProtectedNodeReason reason;
                if (p.IsSyntheticBoundary
                    || p.BoundarySide != TransportGraphBoundarySide.None
                    || (p.SourceNodeId.HasValue && reasons.TryGetValue(p.SourceNodeId.Value, out reason) && reason != ProtectedNodeReason.None))
                    result.Add(i);
            }
            if (run.Points.Count > 1) result.Add(run.Points.Count - 1);
            return result.Distinct().OrderBy(x => x).ToList();
        }

        private static TransportGraphNode GetOrCreateGraphNode(
            IDictionary<string, TransportGraphNode> graphNodes,
            ClipPoint point,
            TransportWay way,
            TransportGraphNetworkFamily family,
            IReadOnlyDictionary<long, List<TransportWay>> incident,
            IReadOnlyDictionary<long, ProtectedNodeReason> reasons,
            MapCoordinateContext context)
        {
            string stableId;
            string physicalId;
            long? sourceNodeId = point.SourceNodeId;
            ProtectedNodeReason protectedReasons;
            IEnumerable<long> sourceWayIds;
            TransportModeClass routingModes;

            if (sourceNodeId.HasValue)
            {
                stableId = SourceGraphNodeId(sourceNodeId.Value, family);
                physicalId = "osm:node:" + sourceNodeId.Value.ToString(CultureInfo.InvariantCulture);
                reasons.TryGetValue(sourceNodeId.Value, out protectedReasons);
                List<TransportWay>? incidentWays;
                if (!incident.TryGetValue(sourceNodeId.Value, out incidentWays) || incidentWays == null) incidentWays = new List<TransportWay> { way };
                TransportWay[] sameFamily = incidentWays.Where(x => ResolveFamily(x) == family).OrderBy(x => x.OsmWayId).ToArray();
                sourceWayIds = sameFamily.Select(x => x.OsmWayId);
                routingModes = sameFamily.Aggregate(TransportModeClass.None, (m, x) => m | x.Semantics.Modes);
            }
            else
            {
                if (point.BoundarySide == TransportGraphBoundarySide.None)
                    throw Fail(TransportTopologyCompilationFailureKind.BoundaryClipFailure, "Synthetic topology point is not on the map boundary.");
                stableId = SyntheticBoundaryNodeId(way.OsmWayId, point.SourceSegmentIndex, point.BoundarySide, family);
                physicalId = "boundary:" + way.OsmWayId.ToString(CultureInfo.InvariantCulture) + ":" + point.SourceSegmentIndex.ToString(CultureInfo.InvariantCulture) + ":" + BoundaryToken(point.BoundarySide);
                protectedReasons = ProtectedNodeReason.BoundaryCrossing | ProtectedNodeReason.OutsideConnectionCandidate;
                sourceWayIds = new[] { way.OsmWayId };
                routingModes = way.Semantics.Modes;
            }

            if (point.BoundarySide != TransportGraphBoundarySide.None)
                protectedReasons |= ProtectedNodeReason.BoundaryCrossing | ProtectedNodeReason.OutsideConnectionCandidate;

            TransportGraphNode? existing;
            if (graphNodes.TryGetValue(stableId, out existing) && existing != null)
            {
                if (Distance(existing.Coordinate, point.Local) > BoundaryToleranceMeters)
                    throw Fail(TransportTopologyCompilationFailureKind.BoundaryClipFailure, "Deterministic graph node ID resolved to inconsistent coordinates: " + stableId + ".");
                return existing;
            }

            TransportGraphNode created = new TransportGraphNode(
                stableId,
                physicalId,
                point.Local,
                family,
                routingModes,
                protectedReasons,
                sourceNodeId,
                point.BoundarySide,
                point.BoundaryDirection,
                sourceWayIds);
            graphNodes.Add(stableId, created);
            return created;
        }

        private static List<TransportGraphRelationMapping> BuildRelationMappings(
            TransportDataset source,
            IReadOnlyList<TransportGraphNode> nodes,
            IReadOnlyList<TransportGraphEdge> edges)
        {
            Dictionary<long, string[]> nodeIds = nodes.Where(x => x.SourceNodeId.HasValue)
                .GroupBy(x => x.SourceNodeId.GetValueOrDefault())
                .ToDictionary(g => g.Key, g => g.Select(x => x.StableId).OrderBy(x => x, StringComparer.Ordinal).ToArray());
            Dictionary<long, string[]> edgeIds = edges.GroupBy(x => x.SourceWayId)
                .ToDictionary(g => g.Key, g => g.OrderBy(x => x.SplitOrdinal).ThenBy(x => x.StableId, StringComparer.Ordinal).Select(x => x.StableId).ToArray());
            HashSet<long> sourceNodeIds = new HashSet<long>(source.Nodes.Select(x => x.OsmNodeId));
            HashSet<long> sourceWayIds = new HashSet<long>(source.Ways.Select(x => x.OsmWayId));
            HashSet<long> sourceRelationIds = new HashSet<long>(source.Relations.Select(x => x.OsmRelationId));

            List<TransportGraphRelationMapping> result = new List<TransportGraphRelationMapping>();
            foreach (TransportRelation relation in source.Relations.OrderBy(x => x.OsmRelationId))
            {
                List<TransportGraphRelationMemberMapping> members = new List<TransportGraphRelationMemberMapping>();
                for (int i = 0; i < relation.OrderedMembers.Count; i++)
                {
                    TransportRelationMember member = relation.OrderedMembers[i];
                    string[] mappedNodes = Array.Empty<string>();
                    string[] mappedEdges = Array.Empty<string>();
                    bool local;
                    if (member.MemberType == TransportRelationMemberType.Node)
                    {
                        local = sourceNodeIds.Contains(member.Reference);
                        string[]? foundNodes;
                        if (nodeIds.TryGetValue(member.Reference, out foundNodes) && foundNodes != null) mappedNodes = foundNodes;
                    }
                    else if (member.MemberType == TransportRelationMemberType.Way)
                    {
                        local = sourceWayIds.Contains(member.Reference);
                        string[]? foundEdges;
                        if (edgeIds.TryGetValue(member.Reference, out foundEdges) && foundEdges != null) mappedEdges = foundEdges;
                    }
                    else local = sourceRelationIds.Contains(member.Reference);

                    if (relation.Semantics.IsRestriction
                        && (StringComparer.OrdinalIgnoreCase.Equals(member.Role, "from")
                            || StringComparer.OrdinalIgnoreCase.Equals(member.Role, "to")
                            || StringComparer.OrdinalIgnoreCase.Equals(member.Role, "via"))
                        && !local)
                        throw Fail(TransportTopologyCompilationFailureKind.UnresolvedCriticalRestriction,
                            "Restriction relation " + relation.OsmRelationId.ToString(CultureInfo.InvariantCulture) + " contains an unresolved locally critical " + member.Role + " member.");

                    members.Add(new TransportGraphRelationMemberMapping(i, member.MemberType, member.Reference, member.Role, local, mappedNodes, mappedEdges));
                }
                result.Add(new TransportGraphRelationMapping(
                    relation.OsmRelationId,
                    relation.Semantics.Type,
                    relation.Semantics.Restriction,
                    relation.Semantics.Route.Length != 0 ? relation.Semantics.Route : relation.Semantics.RouteMaster,
                    members));
            }
            return result;
        }

        private static CrossingCounts DetectCrossings(IReadOnlyList<TransportGraphEdge> edges, IList<TransportGraphDiagnostic> diagnostics)
        {
            List<SegmentRef> segments = new List<SegmentRef>();
            foreach (TransportGraphEdge edge in edges.OrderBy(x => x.StableId, StringComparer.Ordinal))
            {
                for (int i = 0; i < edge.Shape.Count - 1; i++)
                {
                    LocalCoordinate a = edge.Shape[i].Coordinate;
                    LocalCoordinate b = edge.Shape[i + 1].Coordinate;
                    if (Distance(a, b) <= GeometryToleranceMeters) continue;
                    segments.Add(new SegmentRef(edge, i, a, b));
                }
            }

            Dictionary<string, List<int>> cells = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < segments.Count; i++)
            {
                SegmentRef segment = segments[i];
                foreach (string key in EnumerateSegmentCellKeys(segment.A, segment.B))
                {
                    List<int>? list;
                    if (!cells.TryGetValue(key, out list) || list == null)
                    {
                        list = new List<int>();
                        cells[key] = list;
                    }
                    list.Add(i);
                }
            }

            // Ticket #89: each pair is tested in every cell both lie in, but counted once (at its first
            // cell in key order, as before). The pairs seen are kept only for crossing pairs, by number,
            // and pairs whose boxes do not touch cannot cross: the same counts and diagnostics, in the
            // same order, without a string per pair (Paths, SF Everything: 3.8 s of 7.7 s).
            var box = new double[segments.Count * 4];
            for (int i = 0; i < segments.Count; i++)
            {
                box[4 * i] = Math.Min(segments[i].A.X, segments[i].B.X); box[4 * i + 1] = Math.Max(segments[i].A.X, segments[i].B.X);
                box[4 * i + 2] = Math.Min(segments[i].A.Z, segments[i].B.Z); box[4 * i + 3] = Math.Max(segments[i].A.Z, segments[i].B.Z);
            }
            HashSet<long> pairs = new HashSet<long>();
            int gradeSeparated = 0;
            int unresolved = 0;
            foreach (KeyValuePair<string, List<int>> cell in cells.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                int[] ids = cell.Value.Distinct().OrderBy(x => x).ToArray();
                for (int aIndex = 0; aIndex < ids.Length; aIndex++)
                {
                    int ia = ids[aIndex];
                    for (int bIndex = aIndex + 1; bIndex < ids.Length; bIndex++)
                    {
                        int ib = ids[bIndex];
                        if (box[4 * ia + 1] < box[4 * ib] || box[4 * ib + 1] < box[4 * ia] || box[4 * ia + 3] < box[4 * ib + 2] || box[4 * ib + 3] < box[4 * ia + 2]) continue;
                        SegmentRef a = segments[ia];
                        SegmentRef b = segments[ib];
                        if (a.Edge.SourceWayId == b.Edge.SourceWayId) continue;
                        if (!ProperSegmentsIntersect(a.A, a.B, b.A, b.B)) continue;
                        if (SharesEndpointNode(a.Edge, b.Edge)) continue;
                        if (!pairs.Add((long)ia * segments.Count + ib)) continue;

                        if (GradeSeparated(a.Edge, b.Edge))
                        {
                            gradeSeparated++;
                        }
                        else
                        {
                            unresolved++;
                            string code = a.Edge.NetworkFamily == b.Edge.NetworkFamily
                                ? "source-disconnected-geometric-crossing"
                                : "cross-family-geometric-crossing";
                            string message = a.Edge.NetworkFamily == b.Edge.NetworkFamily
                                ? "Same-family source ways geometrically cross without shared OSM topology; 13A preserves them disconnected and does not guess."
                                : "Different transport families geometrically cross without shared source topology; 13A preserves family-specific routing connectivity and does not invent a modal junction.";
                            diagnostics.Add(new TransportGraphDiagnostic(
                                TransportGraphDiagnosticSeverity.Warning,
                                code,
                                "osm:way:" + Math.Min(a.Edge.SourceWayId, b.Edge.SourceWayId).ToString(CultureInfo.InvariantCulture)
                                    + "+osm:way:" + Math.Max(a.Edge.SourceWayId, b.Edge.SourceWayId).ToString(CultureInfo.InvariantCulture),
                                message));
                        }
                    }
                }
            }
            return new CrossingCounts(gradeSeparated, unresolved);
        }

        private static bool GradeSeparated(TransportGraphEdge a, TransportGraphEdge b)
        {
            int layerA = a.Layer ?? 0;
            int layerB = b.Layer ?? 0;
            return a.IsBridge != b.IsBridge
                || a.IsTunnel != b.IsTunnel
                || layerA != layerB
                || EffectiveCovered(a.Covered) != EffectiveCovered(b.Covered)
                || !StringComparer.OrdinalIgnoreCase.Equals(EffectiveLocation(a.Location), EffectiveLocation(b.Location));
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

        private static bool SharesEndpointNode(TransportGraphEdge a, TransportGraphEdge b)
        {
            return StringComparer.Ordinal.Equals(a.FromNodeId, b.FromNodeId)
                || StringComparer.Ordinal.Equals(a.FromNodeId, b.ToNodeId)
                || StringComparer.Ordinal.Equals(a.ToNodeId, b.FromNodeId)
                || StringComparer.Ordinal.Equals(a.ToNodeId, b.ToNodeId);
        }

        private static bool ProperSegmentsIntersect(LocalCoordinate a, LocalCoordinate b, LocalCoordinate c, LocalCoordinate d)
        {
            double o1 = Cross(a, b, c);
            double o2 = Cross(a, b, d);
            double o3 = Cross(c, d, a);
            double o4 = Cross(c, d, b);
            double eps = 1e-9d;
            return ((o1 > eps && o2 < -eps) || (o1 < -eps && o2 > eps))
                && ((o3 > eps && o4 < -eps) || (o3 < -eps && o4 > eps));
        }

        private static double Cross(LocalCoordinate a, LocalCoordinate b, LocalCoordinate p)
        {
            return (b.X - a.X) * (p.Z - a.Z) - (b.Z - a.Z) * (p.X - a.X);
        }

        private static TransportGraphNodeDegreeMetric[] ComputeDegrees(IReadOnlyList<TransportGraphNode> nodes, IReadOnlyList<TransportGraphEdge> edges)
        {
            Dictionary<string, int> degree = nodes.ToDictionary(x => x.StableId, _ => 0, StringComparer.Ordinal);
            foreach (TransportGraphEdge edge in edges)
            {
                if (StringComparer.Ordinal.Equals(edge.FromNodeId, edge.ToNodeId)) degree[edge.FromNodeId] += 2;
                else
                {
                    degree[edge.FromNodeId]++;
                    degree[edge.ToNodeId]++;
                }
            }
            return degree.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new TransportGraphNodeDegreeMetric(x.Key, x.Value)).ToArray();
        }

        private static int CountConnectedComponents(IReadOnlyList<TransportGraphNode> nodes, IReadOnlyList<TransportGraphEdge> edges)
        {
            Dictionary<string, List<string>> adjacency = nodes.ToDictionary(x => x.StableId, _ => new List<string>(), StringComparer.Ordinal);
            foreach (TransportGraphEdge edge in edges)
            {
                adjacency[edge.FromNodeId].Add(edge.ToNodeId);
                if (!StringComparer.Ordinal.Equals(edge.FromNodeId, edge.ToNodeId)) adjacency[edge.ToNodeId].Add(edge.FromNodeId);
            }
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            int components = 0;
            foreach (string start in adjacency.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (!seen.Add(start)) continue;
                components++;
                Queue<string> queue = new Queue<string>();
                queue.Enqueue(start);
                while (queue.Count > 0)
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

        private static Dictionary<long, long[]> BuildRelationIdsByWay(IReadOnlyList<TransportRelation> relations)
        {
            Dictionary<long, List<long>> map = new Dictionary<long, List<long>>();
            foreach (TransportRelation relation in relations.OrderBy(x => x.OsmRelationId))
            {
                foreach (TransportRelationMember member in relation.OrderedMembers.Where(x => x.MemberType == TransportRelationMemberType.Way))
                {
                    List<long>? ids;
                    if (!map.TryGetValue(member.Reference, out ids) || ids == null)
                    {
                        ids = new List<long>();
                        map[member.Reference] = ids;
                    }
                    ids.Add(relation.OsmRelationId);
                }
            }
            return map.ToDictionary(x => x.Key, x => x.Value.Distinct().OrderBy(v => v).ToArray());
        }

        private static TransportGraphShapePoint ToShapePoint(ClipPoint point)
        {
            return new TransportGraphShapePoint(point.Local, point.SourceNodeId, point.SourceSegmentIndex, point.SourceSegmentFraction, point.IsSyntheticBoundary);
        }

        private static double PolylineLength(IReadOnlyList<TransportGraphShapePoint> shape)
        {
            double result = 0d;
            for (int i = 1; i < shape.Count; i++) result += Distance(shape[i - 1].Coordinate, shape[i].Coordinate);
            return result;
        }

        private static bool SamePoint(ClipPoint a, ClipPoint b)
        {
            if (a.SourceNodeId.HasValue && b.SourceNodeId.HasValue && a.SourceNodeId.Value == b.SourceNodeId.Value) return true;
            return Distance(a.Local, b.Local) <= GeometryToleranceMeters
                && a.IsSyntheticBoundary == b.IsSyntheticBoundary
                && a.BoundarySide == b.BoundarySide;
        }

        private static TransportGraphBoundarySide BoundarySide(MapPoint point, double halfWidth, double halfHeight)
        {
            if (Math.Abs(point.X + halfWidth) <= BoundaryToleranceMeters) return TransportGraphBoundarySide.West;
            if (Math.Abs(point.X - halfWidth) <= BoundaryToleranceMeters) return TransportGraphBoundarySide.East;
            if (Math.Abs(point.Z + halfHeight) <= BoundaryToleranceMeters) return TransportGraphBoundarySide.South;
            if (Math.Abs(point.Z - halfHeight) <= BoundaryToleranceMeters) return TransportGraphBoundarySide.North;
            return TransportGraphBoundarySide.None;
        }

        private static MapPoint ToMapPoint(MapCoordinateContext context, LocalCoordinate local)
        {
            Cs2HorizontalCoordinate cs2 = context.LocalToCS2(local);
            return new MapPoint(cs2.X / context.HorizontalScale, cs2.Z / context.HorizontalScale);
        }

        private static LocalCoordinate Interpolate(LocalCoordinate a, LocalCoordinate b, double t)
        {
            return new LocalCoordinate(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);
        }

        private static double Distance(LocalCoordinate a, LocalCoordinate b)
        {
            double dx = a.X - b.X;
            double dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private static int FloorCell(double value) => (int)Math.Floor(value / CrossingGridMeters);

        private static IEnumerable<string> EnumerateSegmentCellKeys(LocalCoordinate a, LocalCoordinate b)
        {
            int x = FloorCell(a.X);
            int z = FloorCell(a.Z);

            double dx = b.X - a.X;
            double dz = b.Z - a.Z;
            // MapCoordinateContext round-trips are sub-millimetre accurate but can
            // leave sub-tolerance residue on an axis that is semantically constant.
            // Crossing broad-phase traversal must use the same geometry tolerance as
            // the topology compiler instead of interpreting that residue as a real
            // grid-row/column transition at t~=0.
            if (Math.Abs(dx) <= GeometryToleranceMeters) dx = 0d;
            if (Math.Abs(dz) <= GeometryToleranceMeters) dz = 0d;

            int endX = dx == 0d ? x : FloorCell(b.X);
            int endZ = dz == 0d ? z : FloorCell(b.Z);
            HashSet<string> emitted = new HashSet<string>(StringComparer.Ordinal);

            string startKey = CellKey(x, z);
            emitted.Add(startKey);
            yield return startKey;
            if (x == endX && z == endZ) yield break;

            int stepX = dx > 0d ? 1 : dx < 0d ? -1 : 0;
            int stepZ = dz > 0d ? 1 : dz < 0d ? -1 : 0;
            double tDeltaX = stepX == 0 ? double.PositiveInfinity : CrossingGridMeters / Math.Abs(dx);
            double tDeltaZ = stepZ == 0 ? double.PositiveInfinity : CrossingGridMeters / Math.Abs(dz);
            double boundaryX = stepX > 0 ? (x + 1) * CrossingGridMeters : x * CrossingGridMeters;
            double boundaryZ = stepZ > 0 ? (z + 1) * CrossingGridMeters : z * CrossingGridMeters;
            double tMaxX = stepX == 0 ? double.PositiveInfinity : (boundaryX - a.X) / dx;
            double tMaxZ = stepZ == 0 ? double.PositiveInfinity : (boundaryZ - a.Z) / dz;
            if (tMaxX < 0d && tMaxX > -1e-12d) tMaxX = 0d;
            if (tMaxZ < 0d && tMaxZ > -1e-12d) tMaxZ = 0d;

            int guard = 0;
            int maximumSteps = checked(Math.Abs(endX - x) + Math.Abs(endZ - z) + 8);
            while ((x != endX || z != endZ) && guard++ < maximumSteps)
            {
                // A straight segment is monotone on each axis. Once traversal has
                // reached the endpoint cell on one axis, it must never leave that
                // cell while the other axis catches up. Near grid boundaries, tiny
                // projection residue can otherwise order the next parametric grid
                // crossing just before the remaining endpoint-axis crossing and make
                // the DDA overshoot the endpoint cell permanently.
                bool canStepX = stepX != 0 && x != endX;
                bool canStepZ = stepZ != 0 && z != endZ;
                double activeTMaxX = canStepX ? tMaxX : double.PositiveInfinity;
                double activeTMaxZ = canStepZ ? tMaxZ : double.PositiveInfinity;

                if (Math.Abs(activeTMaxX - activeTMaxZ) <= 1e-12d)
                {
                    int nextX = canStepX ? x + stepX : x;
                    int nextZ = canStepZ ? z + stepZ : z;
                    if (canStepX)
                    {
                        string sideX = CellKey(nextX, z);
                        if (emitted.Add(sideX)) yield return sideX;
                    }
                    if (canStepZ)
                    {
                        string sideZ = CellKey(x, nextZ);
                        if (emitted.Add(sideZ)) yield return sideZ;
                    }
                    x = nextX;
                    z = nextZ;
                    if (canStepX) tMaxX += tDeltaX;
                    if (canStepZ) tMaxZ += tDeltaZ;
                }
                else if (activeTMaxX < activeTMaxZ)
                {
                    x += stepX;
                    tMaxX += tDeltaX;
                }
                else
                {
                    z += stepZ;
                    tMaxZ += tDeltaZ;
                }

                string key = CellKey(x, z);
                if (emitted.Add(key)) yield return key;
            }

            if (x != endX || z != endZ)
                throw Fail(TransportTopologyCompilationFailureKind.InvalidSourceGeometry, "Deterministic crossing spatial-index traversal failed to reach the segment end cell.");
        }

        private static string CellKey(int x, int z)
        {
            return x.ToString(CultureInfo.InvariantCulture) + ":" + z.ToString(CultureInfo.InvariantCulture);
        }

        private static int CountRepeatedConsecutiveReferences(IReadOnlyList<long> nodeIds)
        {
            int count = 0;
            for (int i = 1; i < nodeIds.Count; i++) if (nodeIds[i] == nodeIds[i - 1]) count++;
            return count;
        }

        private static bool IsEndpoint(TransportWay way, long nodeId)
        {
            return way.OrderedNodeIds[0] == nodeId || way.OrderedNodeIds[way.OrderedNodeIds.Count - 1] == nodeId;
        }

        private static int EffectiveLayer(TransportWay way) => way.Semantics.Layer ?? 0;

        private static string Classification(TransportWay way)
        {
            if (way.Semantics.Highway.Length != 0) return "highway:" + way.Semantics.Highway;
            if (way.Semantics.Railway.Length != 0) return "railway:" + way.Semantics.Railway;
            if (way.Semantics.Route.Length != 0) return "route:" + way.Semantics.Route;
            return "transport:other";
        }

        private static string NameRefKey(TransportWay way)
        {
            return way.Semantics.Name + "\u001f" + way.Semantics.Reference;
        }

        private static void ValidateWaySemantics(TransportWay way)
        {
            if (way.Semantics.LayerRaw.Length != 0 && !way.Semantics.Layer.HasValue)
                throw Fail(TransportTopologyCompilationFailureKind.InvalidSourceGeometry,
                    "Source way " + way.OsmWayId.ToString(CultureInfo.InvariantCulture) + " has a non-numeric OSM layer value that cannot be used for grade-aware topology.");
            if (way.Semantics.IsBridge && way.Semantics.IsTunnel)
                throw Fail(TransportTopologyCompilationFailureKind.ContradictoryGradeTopology,
                    "Source way " + way.OsmWayId.ToString(CultureInfo.InvariantCulture) + " is simultaneously classified as bridge and tunnel.");
        }

        private static TransportGraphNetworkFamily ResolveFamily(TransportWay way)
        {
            TransportModeClass modes = way.Semantics.Modes;
            if ((modes & TransportModeClass.MotorRoad) != 0) return TransportGraphNetworkFamily.Road;
            if ((modes & TransportModeClass.Tram) != 0) return TransportGraphNetworkFamily.Tram;
            if ((modes & (TransportModeClass.Rail | TransportModeClass.LightRail)) != 0) return TransportGraphNetworkFamily.Rail;
            if ((modes & (TransportModeClass.Path | TransportModeClass.Bicycle | TransportModeClass.Pedestrian)) != 0) return TransportGraphNetworkFamily.Path;
            if ((modes & TransportModeClass.Ferry) != 0) return TransportGraphNetworkFamily.Ferry;
            throw Fail(TransportTopologyCompilationFailureKind.UnsupportedTransportFamily,
                "Source way " + way.OsmWayId.ToString(CultureInfo.InvariantCulture) + " has no supported canonical transport family.");
        }

        private static string SourceGraphNodeId(long sourceNodeId, TransportGraphNetworkFamily family)
        {
            return "osm:node:" + sourceNodeId.ToString(CultureInfo.InvariantCulture) + ":family:" + FamilyToken(family);
        }

        private static string SyntheticBoundaryNodeId(long sourceWayId, int sourceSegmentIndex, TransportGraphBoundarySide side, TransportGraphNetworkFamily family)
        {
            return "osm:way:" + sourceWayId.ToString(CultureInfo.InvariantCulture)
                + ":boundary:segment:" + sourceSegmentIndex.ToString("D6", CultureInfo.InvariantCulture)
                + ":" + BoundaryToken(side)
                + ":family:" + FamilyToken(family);
        }

        private static string FamilyToken(TransportGraphNetworkFamily family)
        {
            switch (family)
            {
                case TransportGraphNetworkFamily.Road: return "road";
                case TransportGraphNetworkFamily.Rail: return "rail";
                case TransportGraphNetworkFamily.Tram: return "tram";
                case TransportGraphNetworkFamily.Path: return "path";
                case TransportGraphNetworkFamily.Ferry: return "ferry";
                default: throw new ArgumentOutOfRangeException(nameof(family));
            }
        }

        private static string BoundaryToken(TransportGraphBoundarySide side)
        {
            switch (side)
            {
                case TransportGraphBoundarySide.West: return "west";
                case TransportGraphBoundarySide.East: return "east";
                case TransportGraphBoundarySide.South: return "south";
                case TransportGraphBoundarySide.North: return "north";
                default: return "none";
            }
        }

        private static string TagValue(IReadOnlyList<TransportTag> tags, string key)
        {
            for (int i = 0; i < tags.Count; i++) if (StringComparer.Ordinal.Equals(tags[i].Key, key)) return tags[i].Value;
            return string.Empty;
        }

        private static void AddReason(IDictionary<long, ProtectedNodeReason> reasons, long nodeId, ProtectedNodeReason reason)
        {
            ProtectedNodeReason current;
            reasons.TryGetValue(nodeId, out current);
            reasons[nodeId] = current | reason;
        }

        private static LengthAccumulator GetLength(IDictionary<string, LengthAccumulator> values, string classification)
        {
            LengthAccumulator? result;
            if (!values.TryGetValue(classification, out result) || result == null)
            {
                result = new LengthAccumulator();
                values.Add(classification, result);
            }
            return result;
        }

        private static TransportTopologyCompilationException Fail(TransportTopologyCompilationFailureKind kind, string message)
        {
            return new TransportTopologyCompilationException(kind, message);
        }

        private sealed class LengthAccumulator
        {
            public double Source;
            public double Represented;
        }

        private readonly struct MapPoint
        {
            public MapPoint(double x, double z) { X = x; Z = z; }
            public double X { get; }
            public double Z { get; }
        }

        private readonly struct ProjectedVertex
        {
            public ProjectedVertex(long nodeId, int sourceOrdinal, LocalCoordinate local, MapPoint map)
            {
                NodeId = nodeId; SourceOrdinal = sourceOrdinal; Local = local; Map = map;
            }
            public long NodeId { get; }
            public int SourceOrdinal { get; }
            public LocalCoordinate Local { get; }
            public MapPoint Map { get; }
        }

        private sealed class ProjectedWay
        {
            public ProjectedWay(TransportWay way, ProjectedVertex[] vertices, double sourceLengthMeters, int distinctCoordinateCount)
            {
                Way = way; Vertices = vertices; SourceLengthMeters = sourceLengthMeters; DistinctCoordinateCount = distinctCoordinateCount;
            }
            public TransportWay Way { get; }
            public ProjectedVertex[] Vertices { get; }
            public double SourceLengthMeters { get; }
            public int DistinctCoordinateCount { get; }
        }

        private sealed class ClipPoint
        {
            public ClipPoint(long? sourceNodeId, int sourceNodeOrdinal, int sourceSegmentIndex, double sourceSegmentFraction, LocalCoordinate local, TransportGraphBoundarySide boundarySide, TransportGraphBoundaryDirection boundaryDirection, bool isSyntheticBoundary)
            {
                SourceNodeId = sourceNodeId;
                SourceNodeOrdinal = sourceNodeOrdinal;
                SourceSegmentIndex = sourceSegmentIndex;
                SourceSegmentFraction = sourceSegmentFraction;
                Local = local;
                BoundarySide = boundarySide;
                BoundaryDirection = boundaryDirection;
                IsSyntheticBoundary = isSyntheticBoundary;
            }
            public long? SourceNodeId { get; }
            public int SourceNodeOrdinal { get; }
            public int SourceSegmentIndex { get; }
            public double SourceSegmentFraction { get; }
            public LocalCoordinate Local { get; }
            public TransportGraphBoundarySide BoundarySide { get; }
            public TransportGraphBoundaryDirection BoundaryDirection { get; }
            public bool IsSyntheticBoundary { get; }
        }

        private sealed class ClippedRun
        {
            public List<ClipPoint> Points { get; } = new List<ClipPoint>();
            public bool BoundaryClipped { get; set; }
        }

        private readonly struct SegmentClip
        {
            public SegmentClip(double t0, double t1, MapPoint startMap, MapPoint endMap)
            {
                T0 = t0; T1 = t1; StartMap = startMap; EndMap = endMap;
            }
            public double T0 { get; }
            public double T1 { get; }
            public MapPoint StartMap { get; }
            public MapPoint EndMap { get; }
        }

        private sealed class SegmentRef
        {
            public SegmentRef(TransportGraphEdge edge, int ordinal, LocalCoordinate a, LocalCoordinate b)
            {
                Edge = edge; Ordinal = ordinal; A = a; B = b;
            }
            public TransportGraphEdge Edge { get; }
            public int Ordinal { get; }
            public LocalCoordinate A { get; }
            public LocalCoordinate B { get; }
        }

        private readonly struct CrossingCounts
        {
            public CrossingCounts(int gradeSeparated, int potentialUnresolved)
            {
                GradeSeparated = gradeSeparated; PotentialUnresolved = potentialUnresolved;
            }
            public int GradeSeparated { get; }
            public int PotentialUnresolved { get; }
        }
    }
}
