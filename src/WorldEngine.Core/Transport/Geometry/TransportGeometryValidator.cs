using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Transport.Geometry
{
    public enum TransportGeometryValidationFailureKind
    {
        SourceGraphMismatch = 0,
        MissingGeometryEdge = 1,
        DuplicateIdentity = 2,
        TopologyChanged = 3,
        InvalidCurve = 4,
        ContinuityViolation = 5,
        ErrorEnvelopeExceeded = 6,
        HeadingViolation = 7,
        SourceLineageMismatch = 8,
        CrossingSignatureChanged = 9,
        SelfIntersection = 10,
        MetricMismatch = 11
    }

    public sealed class TransportGeometryValidationException : InvalidOperationException
    {
        public TransportGeometryValidationException(TransportGeometryValidationFailureKind kind, string message, string graphEdgeId = "") : base(message) { Kind = kind; GraphEdgeId = graphEdgeId ?? string.Empty; }
        public TransportGeometryValidationFailureKind Kind { get; }
        public string GraphEdgeId { get; }
    }

    public static class TransportGeometryValidator
    {
        public static void Validate(CanonicalTransportGraph graph, TransportGeometryPlan plan)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (!StringComparer.Ordinal.Equals(plan.CoordinateContextMetadata, graph.CoordinateContextMetadata) || !StringComparer.Ordinal.Equals(plan.SourceGraphIdentity, TransportGeometryIdentity.Sha256(graph.ToCanonicalMetadata())))
                throw Fail(TransportGeometryValidationFailureKind.SourceGraphMismatch, "Geometry plan no longer references the exact accepted 13A graph.");

            if (plan.Edges.Select(x => x.GraphEdgeId).Distinct(StringComparer.Ordinal).Count() != plan.Edges.Count)
                throw Fail(TransportGeometryValidationFailureKind.DuplicateIdentity, "Duplicate geometry edge ID.");
            if (plan.Edges.Count != graph.Edges.Count)
                throw Fail(TransportGeometryValidationFailureKind.MissingGeometryEdge, "Every 13A graph edge must have exactly one 13B geometry result.");

            Dictionary<string, TransportGeometryEdge> geometryById = plan.Edges.ToDictionary(x => x.GraphEdgeId, StringComparer.Ordinal);
            Dictionary<string, TransportGraphNode> nodesById = graph.Nodes.ToDictionary(x => x.StableId, StringComparer.Ordinal);
            HashSet<long> roundaboutLikeWays = FindRoundaboutLikeSourceWays(graph);
            double maxSimpl = 0d, maxSTC = 0d, maxCTS = 0d, sourceLength = 0d, preparedLength = 0d;
            int originalCount = 0, anchorCount = 0;
            foreach (TransportGraphEdge sourceEdge in graph.Edges)
            {
                TransportGeometryEdge? edge;
                if (!geometryById.TryGetValue(sourceEdge.StableId, out edge) || edge == null) throw Fail(TransportGeometryValidationFailureKind.MissingGeometryEdge, "Missing geometry result for graph edge " + sourceEdge.StableId + ".");
                ValidateEdge(sourceEdge, edge, plan.Policy, roundaboutLikeWays.Contains(sourceEdge.SourceWayId), nodesById);
                LocalCoordinate[] source = sourceEdge.Shape.Select(x => x.Coordinate).ToArray();
                List<LocalCoordinate> flat = TransportGeometryMath.FlattenEdge(edge, plan.Policy.CurveValidationToleranceMeters);
                sourceLength += TransportGeometryMath.PolylineLength(source); preparedLength += TransportGeometryMath.PolylineLength(flat);
                originalCount += source.Length; anchorCount += edge.Anchors.Count;
                maxSimpl = Math.Max(maxSimpl, edge.MaximumSimplificationDeviationMeters); maxSTC = Math.Max(maxSTC, edge.MaximumSourceToCurveErrorMeters); maxCTS = Math.Max(maxCTS, edge.MaximumCurveToSourceErrorMeters);
            }

            HashSet<string> sourceCrossings = TransportGeometryMath.CrossingSignature(graph, e => e.Shape.Select(x => x.Coordinate).ToArray());
            HashSet<string> preparedCrossings = TransportGeometryMath.CrossingSignature(graph, plan);
            if (!sourceCrossings.SetEquals(preparedCrossings))
                throw Fail(TransportGeometryValidationFailureKind.CrossingSignatureChanged, "Prepared geometry changed the accepted 13A geometric crossing signature.");

            if (plan.Report.SourceGraphEdgeCount != graph.Edges.Count || plan.Report.GeometryEdgeCount != plan.Edges.Count || plan.Report.OriginalShapePointCount != originalCount || plan.Report.RetainedAnchorCount != anchorCount)
                throw Fail(TransportGeometryValidationFailureKind.MetricMismatch, "Geometry report edge/point metrics do not reconcile with prepared output.");
            if (!Close(plan.Report.SourceLengthMeters, sourceLength) || !Close(plan.Report.PreparedLengthMeters, preparedLength) || !Close(plan.Report.MaximumSimplificationDeviationMeters, maxSimpl) || !Close(plan.Report.MaximumSourceToCurveErrorMeters, maxSTC) || !Close(plan.Report.MaximumCurveToSourceErrorMeters, maxCTS) || plan.Report.FailedEdgeCount != 0)
                throw Fail(TransportGeometryValidationFailureKind.MetricMismatch, "Geometry report length/error metrics do not reconcile with prepared output.");
        }

        private static void ValidateEdge(TransportGraphEdge sourceEdge, TransportGeometryEdge edge, TransportGeometryPolicy policy, bool roundaboutLike, IReadOnlyDictionary<string, TransportGraphNode> nodesById)
        {
            if (edge.Disposition != GeometryDispositionKind.Prepared) throw Fail(TransportGeometryValidationFailureKind.MissingGeometryEdge, "A represented 13A edge has a failed 13B geometry disposition: " + sourceEdge.StableId + ".");
            if (edge.SourceWayId != sourceEdge.SourceWayId || !StringComparer.Ordinal.Equals(edge.FromNodeId, sourceEdge.FromNodeId) || !StringComparer.Ordinal.Equals(edge.ToNodeId, sourceEdge.ToNodeId) || edge.NetworkFamily != sourceEdge.NetworkFamily || edge.Modes != sourceEdge.Modes || edge.Oneway != sourceEdge.Oneway || !StringComparer.Ordinal.Equals(edge.Classification, sourceEdge.Classification) || edge.IsBridge != sourceEdge.IsBridge || edge.IsTunnel != sourceEdge.IsTunnel || edge.Layer != sourceEdge.Layer || !StringComparer.Ordinal.Equals(edge.Covered, sourceEdge.Covered) || !StringComparer.Ordinal.Equals(edge.Location, sourceEdge.Location) || edge.BoundaryClipped != sourceEdge.BoundaryClipped || !edge.SourceRelationIds.SequenceEqual(sourceEdge.SourceRelationIds))
                throw Fail(TransportGeometryValidationFailureKind.TopologyChanged, "13B changed topology/grade/source lineage for graph edge " + sourceEdge.StableId + ".");
            if (edge.OriginalShapePointCount != sourceEdge.Shape.Count) throw Fail(TransportGeometryValidationFailureKind.SourceLineageMismatch, "Original source shape-point count changed for " + sourceEdge.StableId + ".");
            if (edge.Spans.Count == 0) throw Fail(TransportGeometryValidationFailureKind.InvalidCurve, "Prepared edge has no cubic spans: " + sourceEdge.StableId + ".");

            TransportGraphNode from;
            TransportGraphNode to;
            if (!nodesById.TryGetValue(sourceEdge.FromNodeId, out from!) || !nodesById.TryGetValue(sourceEdge.ToNodeId, out to!))
                throw Fail(TransportGeometryValidationFailureKind.TopologyChanged, "Prepared edge references a missing accepted graph endpoint: " + sourceEdge.StableId + ".");
            if (TransportGeometryMath.Distance(edge.Spans[0].P0, from.Coordinate) > TransportGeometryMath.CoordinateToleranceMeters || TransportGeometryMath.Distance(edge.Spans[edge.Spans.Count - 1].P3, to.Coordinate) > TransportGeometryMath.CoordinateToleranceMeters)
                throw Fail(TransportGeometryValidationFailureKind.TopologyChanged, "Prepared edge moved a protected 13A graph endpoint: " + sourceEdge.StableId + ".");
            if (from.IsBoundary && edge.Spans[0].P0 != from.Coordinate || to.IsBoundary && edge.Spans[edge.Spans.Count - 1].P3 != to.Coordinate)
                throw Fail(TransportGeometryValidationFailureKind.TopologyChanged, "Prepared edge moved an exact 13A boundary node: " + sourceEdge.StableId + ".");

            if (edge.Anchors.Select(x => x.SourceShapeIndex).Distinct().Count() != edge.Anchors.Count || edge.Anchors.Count < 2 || edge.Anchors[0].SourceShapeIndex != 0 || edge.Anchors[edge.Anchors.Count - 1].SourceShapeIndex != sourceEdge.Shape.Count - 1)
                throw Fail(TransportGeometryValidationFailureKind.SourceLineageMismatch, "Geometry anchors are incomplete or duplicated for " + sourceEdge.StableId + ".");
            foreach (GeometryAnchor a in edge.Anchors)
            {
                if (a.SourceShapeIndex < 0 || a.SourceShapeIndex >= sourceEdge.Shape.Count || a.Coordinate != sourceEdge.Shape[a.SourceShapeIndex].Coordinate) throw Fail(TransportGeometryValidationFailureKind.SourceLineageMismatch, "Geometry anchor lost exact source-shape lineage for " + sourceEdge.StableId + ".");
            }

            HashSet<string> spanIds = new HashSet<string>(StringComparer.Ordinal);
            int expectedStart = 0;
            for (int i = 0; i < edge.Spans.Count; i++)
            {
                CubicBezierSpan s = edge.Spans[i];
                if (!spanIds.Add(s.StableId) || !StringComparer.Ordinal.Equals(s.ParentGraphEdgeId, edge.GraphEdgeId) || s.Ordinal != i || !StringComparer.Ordinal.Equals(s.StableId, edge.GraphEdgeId + ":curve:" + i.ToString("D4", CultureInfo.InvariantCulture))) throw Fail(TransportGeometryValidationFailureKind.DuplicateIdentity, "Curve-span identity/order is invalid for " + sourceEdge.StableId + ".");
                if (s.SourceStartIndex != expectedStart || s.SourceEndIndex <= s.SourceStartIndex || s.SourceEndIndex >= sourceEdge.Shape.Count) throw Fail(TransportGeometryValidationFailureKind.SourceLineageMismatch, "Curve spans do not cover source traversal contiguously for " + sourceEdge.StableId + ".");
                expectedStart = s.SourceEndIndex;
                if (i > 0 && TransportGeometryMath.Distance(edge.Spans[i - 1].P3, s.P0) > TransportGeometryMath.CoordinateToleranceMeters) throw Fail(TransportGeometryValidationFailureKind.ContinuityViolation, "Cubic spans are not C0-continuous for " + sourceEdge.StableId + ".");
                if (s.SmoothJoinToPrevious && i > 0)
                {
                    double a = TransportGeometryMath.HeadingDegrees(edge.Spans[i - 1].P2, edge.Spans[i - 1].P3), b = TransportGeometryMath.HeadingDegrees(s.P0, s.P1);
                    if (TransportGeometryMath.HeadingDifferenceDegrees(a, b) > 1e-5d) throw Fail(TransportGeometryValidationFailureKind.ContinuityViolation, "Cubic span falsely claims smooth G1 join for " + sourceEdge.StableId + ".");
                }
            }
            if (expectedStart != sourceEdge.Shape.Count - 1) throw Fail(TransportGeometryValidationFailureKind.SourceLineageMismatch, "Curve spans do not cover the complete source traversal for " + sourceEdge.StableId + ".");
            HashSet<int> spanBoundaries = new HashSet<int>();
            foreach (CubicBezierSpan span in edge.Spans) { spanBoundaries.Add(span.SourceStartIndex); spanBoundaries.Add(span.SourceEndIndex); }
            if (edge.Anchors.Any(anchor => !spanBoundaries.Contains(anchor.SourceShapeIndex)))
                throw Fail(TransportGeometryValidationFailureKind.SourceLineageMismatch, "A retained geometry anchor is not a cubic-span boundary for " + sourceEdge.StableId + ".");

            LocalCoordinate[] source = sourceEdge.Shape.Select(x => x.Coordinate).ToArray();
            LocalCoordinate[] anchorLine = edge.Anchors.Select(x => x.Coordinate).ToArray();
            double simplificationError = 0d;
            for (int i = 0; i < source.Length; i++) simplificationError = Math.Max(simplificationError, TransportGeometryMath.PointPolylineDistance(source[i], anchorLine));
            bool rampLike = IsRamp(sourceEdge);
            double effectiveSimplification = policy.MaximumSimplificationDeviationMeters * (rampLike ? policy.RampToleranceMultiplier : 1d) * (roundaboutLike ? policy.RoundaboutToleranceMultiplier : 1d);
            double simplificationMetricTolerance = 1e-7d * Math.Max(1d, simplificationError);
            if (simplificationError > effectiveSimplification + 1e-8d)
                throw Fail(TransportGeometryValidationFailureKind.ErrorEnvelopeExceeded,
                    "Prepared simplification exceeds policy for " + sourceEdge.StableId + ". "
                    + ErrorMetricDetail(sourceEdge, policy, roundaboutLike, edge.MaximumSimplificationDeviationMeters, simplificationError, effectiveSimplification), sourceEdge.StableId);
            if (Math.Abs(edge.MaximumSimplificationDeviationMeters - simplificationError) > simplificationMetricTolerance)
                throw Fail(TransportGeometryValidationFailureKind.MetricMismatch,
                    "Prepared simplification metric disagrees with independent validation for " + sourceEdge.StableId + ". "
                    + ErrorMetricDetail(sourceEdge, policy, roundaboutLike, edge.MaximumSimplificationDeviationMeters, simplificationError, effectiveSimplification), sourceEdge.StableId);
            List<LocalCoordinate> prepared = TransportGeometryMath.FlattenEdge(edge, policy.CurveValidationToleranceMeters);
            TransportGeometryMath.MaximumBidirectionalError(source, prepared, out double stc, out double cts);
            double effective = policy.MaximumCurveErrorMeters * (rampLike ? policy.RampToleranceMultiplier : 1d) * (roundaboutLike ? policy.RoundaboutToleranceMultiplier : 1d);
            if (stc > effective + policy.CurveValidationToleranceMeters + 1e-8d || cts > effective + policy.CurveValidationToleranceMeters + 1e-8d || edge.MaximumSourceToCurveErrorMeters > effective + 1e-8d || edge.MaximumCurveToSourceErrorMeters > effective + 1e-8d)
                throw Fail(TransportGeometryValidationFailureKind.ErrorEnvelopeExceeded,
                    "Prepared cubic geometry exceeds its bidirectional fit-error envelope for " + sourceEdge.StableId + ". "
                    + CurveMetricDetail(sourceEdge, policy, roundaboutLike, edge.MaximumSourceToCurveErrorMeters, edge.MaximumCurveToSourceErrorMeters, stc, cts, effective), sourceEdge.StableId);
            if (edge.MaximumSourceToCurveErrorMeters + policy.CurveValidationToleranceMeters * 2d < stc || edge.MaximumCurveToSourceErrorMeters + policy.CurveValidationToleranceMeters * 2d < cts)
                throw Fail(TransportGeometryValidationFailureKind.MetricMismatch,
                    "Stored curve-error metrics under-report independently measured geometry error for " + sourceEdge.StableId + ". "
                    + CurveMetricDetail(sourceEdge, policy, roundaboutLike, edge.MaximumSourceToCurveErrorMeters, edge.MaximumCurveToSourceErrorMeters, stc, cts, effective), sourceEdge.StableId);

            double sourceStartHeading = TransportGeometryMath.HeadingDegrees(source[0], source[1]), sourceEndHeading = TransportGeometryMath.HeadingDegrees(source[source.Length - 2], source[source.Length - 1]);
            double preparedStartHeading = TransportGeometryMath.HeadingDegrees(edge.Spans[0].P0, edge.Spans[0].P1), preparedEndHeading = TransportGeometryMath.HeadingDegrees(edge.Spans[edge.Spans.Count - 1].P2, edge.Spans[edge.Spans.Count - 1].P3);
            double startError = TransportGeometryMath.HeadingDifferenceDegrees(sourceStartHeading, preparedStartHeading), endError = TransportGeometryMath.HeadingDifferenceDegrees(sourceEndHeading, preparedEndHeading);
            if (startError > policy.JunctionApproachHeadingToleranceDegrees + 1e-8d || endError > policy.JunctionApproachHeadingToleranceDegrees + 1e-8d) throw Fail(TransportGeometryValidationFailureKind.HeadingViolation, "Prepared endpoint heading changed beyond policy for " + sourceEdge.StableId + ".");
            if (TransportGeometryMath.HasSelfIntersection(prepared, StringComparer.Ordinal.Equals(sourceEdge.FromNodeId, sourceEdge.ToNodeId)) && !TransportGeometryMath.HasSelfIntersection(source, StringComparer.Ordinal.Equals(sourceEdge.FromNodeId, sourceEdge.ToNodeId))) throw Fail(TransportGeometryValidationFailureKind.SelfIntersection, "Prepared geometry introduced a new self-intersection for " + sourceEdge.StableId + ".");
        }

        private static bool IsRamp(TransportGraphEdge edge)
        {
            string c = edge.Classification ?? string.Empty;
            return c.EndsWith("_link", StringComparison.OrdinalIgnoreCase)
                || c.IndexOf("motorway_link", StringComparison.OrdinalIgnoreCase) >= 0
                || c.IndexOf("trunk_link", StringComparison.OrdinalIgnoreCase) >= 0
                || c.IndexOf("primary_link", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ErrorMetricDetail(TransportGraphEdge edge, TransportGeometryPolicy policy, bool roundaboutLike, double stored, double measured, double effective)
        {
            bool ramp = IsRamp(edge);
            return "storedDeviationMeters=" + stored.ToString("R", CultureInfo.InvariantCulture)
                + " measuredDeviationMeters=" + measured.ToString("R", CultureInfo.InvariantCulture)
                + " effectiveToleranceMeters=" + effective.ToString("R", CultureInfo.InvariantCulture)
                + " classification=" + (edge.Classification ?? string.Empty)
                + " isRamp=" + (ramp ? "true" : "false")
                + " rampToleranceMultiplier=" + policy.RampToleranceMultiplier.ToString("R", CultureInfo.InvariantCulture)
                + " roundaboutLike=" + (roundaboutLike ? "true" : "false")
                + " roundaboutToleranceMultiplier=" + policy.RoundaboutToleranceMultiplier.ToString("R", CultureInfo.InvariantCulture)
                + " policyVersion=" + policy.ProcessingVersion + ".";
        }

        private static string CurveMetricDetail(TransportGraphEdge edge, TransportGeometryPolicy policy, bool roundaboutLike, double storedSourceToCurve, double storedCurveToSource, double measuredSourceToCurve, double measuredCurveToSource, double effective)
        {
            bool ramp = IsRamp(edge);
            return "storedSourceToCurveMeters=" + storedSourceToCurve.ToString("R", CultureInfo.InvariantCulture)
                + " storedCurveToSourceMeters=" + storedCurveToSource.ToString("R", CultureInfo.InvariantCulture)
                + " measuredSourceToCurveMeters=" + measuredSourceToCurve.ToString("R", CultureInfo.InvariantCulture)
                + " measuredCurveToSourceMeters=" + measuredCurveToSource.ToString("R", CultureInfo.InvariantCulture)
                + " effectiveToleranceMeters=" + effective.ToString("R", CultureInfo.InvariantCulture)
                + " validationToleranceMeters=" + policy.CurveValidationToleranceMeters.ToString("R", CultureInfo.InvariantCulture)
                + " classification=" + (edge.Classification ?? string.Empty)
                + " isRamp=" + (ramp ? "true" : "false")
                + " rampToleranceMultiplier=" + policy.RampToleranceMultiplier.ToString("R", CultureInfo.InvariantCulture)
                + " roundaboutLike=" + (roundaboutLike ? "true" : "false")
                + " roundaboutToleranceMultiplier=" + policy.RoundaboutToleranceMultiplier.ToString("R", CultureInfo.InvariantCulture)
                + " policyVersion=" + policy.ProcessingVersion + ".";
        }
        private static HashSet<long> FindRoundaboutLikeSourceWays(CanonicalTransportGraph graph)
        {
            HashSet<long> result = new HashSet<long>();
            foreach (IGrouping<long, TransportGraphEdge> group in graph.Edges.GroupBy(x => x.SourceWayId))
            {
                TransportGraphEdge[] edges = group.OrderBy(x => x.SplitOrdinal).ToArray();
                if (edges.Length == 0 || edges.Any(x => x.Oneway == TransportOnewayDirection.Bidirectional || x.Oneway == TransportOnewayDirection.Unspecified)) continue;
                if (edges.Any(x => StringComparer.Ordinal.Equals(x.FromNodeId, x.ToNodeId))) { result.Add(group.Key); continue; }
                Dictionary<string, int> degree = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (TransportGraphEdge e in edges)
                {
                    if (!degree.ContainsKey(e.FromNodeId)) degree[e.FromNodeId] = 0;
                    if (!degree.ContainsKey(e.ToNodeId)) degree[e.ToNodeId] = 0;
                    degree[e.FromNodeId]++;
                    degree[e.ToNodeId]++;
                }
                if (degree.Count > 1 && degree.Values.All(x => x == 2)) result.Add(group.Key);
            }
            return result;
        }
        private static bool Close(double a, double b) => Math.Abs(a - b) <= 1e-6d * Math.Max(1d, Math.Max(Math.Abs(a), Math.Abs(b)));
        private static TransportGeometryValidationException Fail(TransportGeometryValidationFailureKind kind, string message, string graphEdgeId = "") => new TransportGeometryValidationException(kind, message, graphEdgeId);
    }
}
