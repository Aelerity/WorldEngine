using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Transport.Geometry
{
    public enum TransportGeometryPreparationFailureKind
    {
        InvalidGraph = 0,
        InvalidSourceGeometry = 1,
        UnsatisfiedErrorEnvelope = 2,
        WorkBoundExceeded = 3,
        TopologyChanged = 4
    }

    public sealed class TransportGeometryPreparationException : InvalidOperationException
    {
        public TransportGeometryPreparationException(TransportGeometryPreparationFailureKind kind, string message) : base(message) { Kind = kind; }
        public TransportGeometryPreparationFailureKind Kind { get; }
    }

    public sealed class TransportGeometryPreparer
    {
        public TransportGeometryPlan Prepare(CanonicalTransportGraph graph, TransportGeometryPolicy? policy = null)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            TransportGeometryPolicy p = policy ?? new TransportGeometryPolicy();
            TransportGeometryPlan plan = BuildPlan(graph, p, false);
            try
            {
                TransportGeometryValidator.Validate(graph, plan);
                return plan;
            }
            catch (TransportGeometryValidationException ex) when (ex.Kind == TransportGeometryValidationFailureKind.CrossingSignatureChanged || ex.Kind == TransportGeometryValidationFailureKind.SelfIntersection)
            {
                TransportGeometryPlan safe = BuildPlan(graph, p, true);
                TransportGeometryValidator.Validate(graph, safe);
                return safe;
            }
        }

        private static TransportGeometryPlan BuildPlan(CanonicalTransportGraph graph, TransportGeometryPolicy p, bool forceExactSafetyFallback)
        {
            HashSet<long> roundaboutLikeWays = FindRoundaboutLikeSourceWays(graph);
            List<TransportGeometryEdge> prepared = new List<TransportGeometryEdge>();
            List<TransportGeometryDiagnostic> diagnostics = new List<TransportGeometryDiagnostic>();
            if (forceExactSafetyFallback)
                diagnostics.Add(new TransportGeometryDiagnostic(GeometryDiagnosticSeverity.Warning, "GLOBAL_TOPOLOGY_SAFETY_FALLBACK", string.Empty, "A candidate reduction/fitted geometry changed the accepted crossing/self-intersection signature; 13B deterministically fell back to exact source-segment cubic geometry while retaining the requested policy identity."));
            int originalCount = 0, anchorCount = 0, recursiveEdges = 0, straightEdges = 0, roundabouts = 0, ramps = 0;
            double sourceLength = 0d, preparedLength = 0d, maxSimplification = 0d, maxSourceCurve = 0d, maxCurveSource = 0d;

            foreach (TransportGraphEdge edge in graph.Edges.OrderBy(x => x.StableId, StringComparer.Ordinal))
            {
                bool roundaboutLike = roundaboutLikeWays.Contains(edge.SourceWayId);
                TransportGeometryEdge g = PrepareEdge(edge, p, roundaboutLike, forceExactSafetyFallback, diagnostics, out bool recursed, out bool straightFallback);
                prepared.Add(g);
                originalCount += edge.Shape.Count; anchorCount += g.Anchors.Count;
                sourceLength += TransportGeometryMath.PolylineLength(edge.Shape.Select(x => x.Coordinate).ToArray());
                preparedLength += g.Spans.Sum(span => TransportGeometryMath.PolylineLength(TransportGeometryMath.Flatten(span, p.CurveValidationToleranceMeters)));
                maxSimplification = Math.Max(maxSimplification, g.MaximumSimplificationDeviationMeters);
                maxSourceCurve = Math.Max(maxSourceCurve, g.MaximumSourceToCurveErrorMeters);
                maxCurveSource = Math.Max(maxCurveSource, g.MaximumCurveToSourceErrorMeters);
                if (recursed) recursiveEdges++; if (straightFallback) straightEdges++;
                if (roundaboutLike) roundabouts++; if (IsRamp(edge)) ramps++;
            }

            TransportGeometryReport report = new TransportGeometryReport(graph.Edges.Count, prepared.Count, originalCount, anchorCount, sourceLength, preparedLength, maxSimplification, maxSourceCurve, maxCurveSource, recursiveEdges, straightEdges, roundabouts, ramps, 0, diagnostics);
            return new TransportGeometryPlan(graph.CoordinateContextMetadata, TransportGeometryIdentity.Sha256(graph.ToCanonicalMetadata()), p, prepared, report);
        }

        private static TransportGeometryEdge PrepareEdge(TransportGraphEdge edge, TransportGeometryPolicy policy, bool roundaboutLike, bool forceExactSafetyFallback, IList<TransportGeometryDiagnostic> diagnostics, out bool recursed, out bool straightFallback)
        {
            if (edge.Shape.Count < 2) throw Fail(TransportGeometryPreparationFailureKind.InvalidSourceGeometry, "Graph edge has insufficient source geometry: " + edge.StableId + ".");
            LocalCoordinate[] source = edge.Shape.Select(x => x.Coordinate).ToArray();
            for (int i = 1; i < source.Length; i++) if (TransportGeometryMath.Distance(source[i - 1], source[i]) <= TransportGeometryMath.CoordinateToleranceMeters) throw Fail(TransportGeometryPreparationFailureKind.InvalidSourceGeometry, "Graph edge contains zero-length source geometry: " + edge.StableId + ".");

            double tolerance = forceExactSafetyFallback ? 0d : EffectiveSimplificationTolerance(edge, policy, roundaboutLike);
            SortedDictionary<int, GeometryAnchorReason> reasons = DetectMandatoryAnchors(edge, source, policy, roundaboutLike);
            if (tolerance == 0d)
                for (int i = 0; i < source.Length; i++) AddReason(reasons, i, i == 0 || i == source.Length - 1 ? GeometryAnchorReason.GraphEndpoint : GeometryAnchorReason.PolicyRequired);
            else
                SimplifyConstrained(source, reasons, tolerance);

            List<int> retained = reasons.Keys.OrderBy(x => x).ToList();
            double preFitSimplificationError = MaximumDeviationFromRetained(source, retained);
            if (preFitSimplificationError > tolerance + 1e-8d) throw Fail(TransportGeometryPreparationFailureKind.UnsatisfiedErrorEnvelope, "Simplification exceeded its metric envelope for " + edge.StableId + ".");

            List<RawSpan> rawSpans = new List<RawSpan>(); recursed = false; straightFallback = forceExactSafetyFallback;
            if (forceExactSafetyFallback)
            {
                for (int i = 1; i < source.Length; i++) rawSpans.Add(Straight(source, i - 1, i));
            }
            else
            {
                for (int i = 1; i < retained.Count; i++)
                    FitRange(edge, source, retained[i - 1], retained[i], policy, roundaboutLike, 0, reasons, rawSpans, ref recursed, ref straightFallback);
            }

            rawSpans = rawSpans.OrderBy(x => x.StartIndex).ThenBy(x => x.EndIndex).ToList();
            List<CubicBezierSpan> spans = new List<CubicBezierSpan>(rawSpans.Count);
            double maxSTC = 0d, maxCTS = 0d;
            for (int i = 0; i < rawSpans.Count; i++)
            {
                RawSpan r = rawSpans[i];
                bool smoothJoin = false;
                if (i > 0)
                {
                    RawSpan prev = rawSpans[i - 1];
                    double ah = TransportGeometryMath.HeadingDegrees(prev.P2, prev.P3);
                    double bh = TransportGeometryMath.HeadingDegrees(r.P0, r.P1);
                    smoothJoin = TransportGeometryMath.HeadingDifferenceDegrees(ah, bh) <= 1e-6d;
                }
                CubicBezierSpan tmp = new CubicBezierSpan(edge.StableId + ":curve:" + i.ToString("D4", CultureInfo.InvariantCulture), edge.StableId, i, r.P0, r.P1, r.P2, r.P3, r.StartIndex, r.EndIndex, r.SourceToCurve, r.CurveToSource, r.IsStraight, smoothJoin);
                spans.Add(tmp); maxSTC = Math.Max(maxSTC, r.SourceToCurve); maxCTS = Math.Max(maxCTS, r.CurveToSource);
            }

            double startError = HeadingErrorAtStart(source, spans), endError = HeadingErrorAtEnd(source, spans);
            if (startError > policy.JunctionApproachHeadingToleranceDegrees + 1e-8d || endError > policy.JunctionApproachHeadingToleranceDegrees + 1e-8d)
                throw Fail(TransportGeometryPreparationFailureKind.UnsatisfiedErrorEnvelope, "Prepared endpoint heading exceeded policy for " + edge.StableId + ".");

            GeometryAnchor[] anchors = reasons.OrderBy(x => x.Key).Select(x => new GeometryAnchor(x.Key, source[x.Key], x.Value)).ToArray();
            // Recursive curve fitting may add deterministic ErrorSplit anchors after
            // the Douglas-Peucker pass. The persisted simplification metric describes
            // the FINAL retained-anchor polyline, so recompute it after fitting rather
            // than reporting the now-stale pre-fit DP metric. The pre-fit metric above
            // remains the fail-closed simplification-envelope gate.
            double simplificationError = MaximumDeviationFromRetained(source, anchors.Select(x => x.SourceShapeIndex).ToArray());
            double effectiveSimplificationTolerance = EffectiveSimplificationTolerance(edge, policy, roundaboutLike);
            if (!forceExactSafetyFallback && simplificationError > effectiveSimplificationTolerance + 1e-8d)
            {
                bool ramp = IsRamp(edge);
                diagnostics.Add(new TransportGeometryDiagnostic(
                    GeometryDiagnosticSeverity.Warning,
                    "EDGE_SIMPLIFICATION_EXACT_FALLBACK",
                    edge.StableId,
                    "Final recursive-fit anchors exceeded the accepted simplification envelope; rebuilding only this graph edge from exact source segments. "
                    + "storedDeviationMeters=" + simplificationError.ToString("R", CultureInfo.InvariantCulture)
                    + " measuredDeviationMeters=" + simplificationError.ToString("R", CultureInfo.InvariantCulture)
                    + " effectiveToleranceMeters=" + effectiveSimplificationTolerance.ToString("R", CultureInfo.InvariantCulture)
                    + " classification=" + (edge.Classification ?? string.Empty)
                    + " isRamp=" + (ramp ? "true" : "false")
                    + " rampToleranceMultiplier=" + policy.RampToleranceMultiplier.ToString("R", CultureInfo.InvariantCulture)
                    + " roundaboutLike=" + (roundaboutLike ? "true" : "false")
                    + " roundaboutToleranceMultiplier=" + policy.RoundaboutToleranceMultiplier.ToString("R", CultureInfo.InvariantCulture)
                    + " policyVersion=" + policy.ProcessingVersion + "."));
                return PrepareEdge(edge, policy, roundaboutLike, true, diagnostics, out recursed, out straightFallback);
            }
            diagnostics.Add(new TransportGeometryDiagnostic(GeometryDiagnosticSeverity.Info, "GEOMETRY_PREPARED", edge.StableId, "Prepared " + edge.Shape.Count.ToString(CultureInfo.InvariantCulture) + " source points as " + anchors.Length.ToString(CultureInfo.InvariantCulture) + " anchors and " + spans.Count.ToString(CultureInfo.InvariantCulture) + " cubic spans."));
            return new TransportGeometryEdge(edge.StableId, edge.SourceWayId, edge.FromNodeId, edge.ToNodeId, edge.NetworkFamily, edge.Modes, edge.Oneway, edge.Classification, edge.IsBridge, edge.IsTunnel, edge.Layer, edge.Covered, edge.Location, edge.BoundaryClipped, edge.Shape.Count, anchors, spans, simplificationError, maxSTC, maxCTS, startError, endError, GeometryDispositionKind.Prepared, forceExactSafetyFallback ? "prepared-exact-source-safety-fallback" : "prepared-with-bounded-topology-preserving-geometry", edge.SourceRelationIds);
        }

        private static SortedDictionary<int, GeometryAnchorReason> DetectMandatoryAnchors(TransportGraphEdge edge, LocalCoordinate[] source, TransportGeometryPolicy policy, bool roundaboutLike)
        {
            SortedDictionary<int, GeometryAnchorReason> result = new SortedDictionary<int, GeometryAnchorReason>();
            AddReason(result, 0, GeometryAnchorReason.GraphEndpoint); AddReason(result, source.Length - 1, GeometryAnchorReason.GraphEndpoint);
            if (source.Length > 2) { AddReason(result, 1, GeometryAnchorReason.PolicyRequired); AddReason(result, source.Length - 2, GeometryAnchorReason.PolicyRequired); }
            bool ramp = IsRamp(edge), roundabout = roundaboutLike;
            double[] turns = new double[source.Length];
            for (int i = 1; i < source.Length - 1; i++) turns[i] = TransportGeometryMath.SignedTurnDegrees(source[i - 1], source[i], source[i + 1]);
            for (int i = 1; i < source.Length - 1; i++)
            {
                double abs = Math.Abs(turns[i]);
                if (abs >= policy.CurvatureAnchorThresholdDegrees) AddReason(result, i, GeometryAnchorReason.SharpHeadingChange);
                double prev = i > 1 ? Math.Abs(turns[i - 1]) : -1d, next = i + 1 < source.Length - 1 ? Math.Abs(turns[i + 1]) : -1d;
                if (abs >= policy.CurvatureAnchorThresholdDegrees * 0.5d && abs >= prev && abs >= next) AddReason(result, i, GeometryAnchorReason.CurvatureExtremum);
                if (abs >= 150d) AddReason(result, i, GeometryAnchorReason.Reversal);
                if (ramp && abs >= policy.CurvatureAnchorThresholdDegrees * 0.5d) AddReason(result, i, GeometryAnchorReason.RampOrLink);
                if (roundabout && abs >= policy.CurvatureAnchorThresholdDegrees * 0.35d) AddReason(result, i, GeometryAnchorReason.Roundabout);
            }

            // An S-curve does not require opposite-signed curvature samples to be
            // adjacent. Real/source polylines commonly pass through a short straight
            // or near-straight interval between curvature lobes. Track successive
            // significant signed turns across that neutral interval and retain one
            // deterministic midpoint anchor whenever the curvature sign changes.
            // This preserves the inflection structure without promoting sub-degree
            // digitization noise into mandatory anchors.
            const double inflectionTurnThresholdDegrees = 1d;
            int previousSignificantTurnIndex = -1;
            for (int i = 1; i < source.Length - 1; i++)
            {
                if (Math.Abs(turns[i]) < inflectionTurnThresholdDegrees) continue;
                if (previousSignificantTurnIndex >= 1
                    && Math.Sign(turns[previousSignificantTurnIndex]) != Math.Sign(turns[i]))
                {
                    int neutralStart = previousSignificantTurnIndex + 1;
                    int neutralEnd = i - 1;
                    int inflectionIndex = neutralStart <= neutralEnd
                        ? neutralStart + (neutralEnd - neutralStart) / 2
                        : i;
                    AddReason(result, inflectionIndex, GeometryAnchorReason.Inflection);
                }
                previousSignificantTurnIndex = i;
            }
            return result;
        }

        private static void SimplifyConstrained(LocalCoordinate[] source, SortedDictionary<int, GeometryAnchorReason> reasons, double tolerance)
        {
            int[] mandatory = reasons.Keys.OrderBy(x => x).ToArray();
            for (int i = 1; i < mandatory.Length; i++) DouglasPeucker(source, mandatory[i - 1], mandatory[i], tolerance, reasons);
        }

        private static void DouglasPeucker(LocalCoordinate[] source, int start, int end, double tolerance, SortedDictionary<int, GeometryAnchorReason> reasons)
        {
            if (end <= start + 1) return;
            double best = -1d; int bestIndex = -1;
            for (int i = start + 1; i < end; i++)
            {
                double d = TransportGeometryMath.PointSegmentDistance(source[i], source[start], source[end]);
                if (d > best + 1e-12d) { best = d; bestIndex = i; }
            }
            if (best > tolerance && bestIndex > start)
            { AddReason(reasons, bestIndex, GeometryAnchorReason.ErrorSplit); DouglasPeucker(source, start, bestIndex, tolerance, reasons); DouglasPeucker(source, bestIndex, end, tolerance, reasons); }
        }

        private static void FitRange(TransportGraphEdge edge, LocalCoordinate[] source, int start, int end, TransportGeometryPolicy policy, bool roundaboutLike, int depth, SortedDictionary<int, GeometryAnchorReason> reasons, IList<RawSpan> output, ref bool recursed, ref bool straightFallback)
        {
            if (end <= start) throw Fail(TransportGeometryPreparationFailureKind.InvalidSourceGeometry, "Invalid source fit range for " + edge.StableId + ".");
            double maxError = EffectiveCurveTolerance(edge, policy, roundaboutLike);
            bool exactZero = maxError == 0d;
            if (exactZero || end == start + 1)
            {
                for (int i = start + 1; i <= end; i++) { output.Add(Straight(source, i - 1, i)); if (end > start + 1) straightFallback = true; }
                return;
            }

            RawSpan candidate = Candidate(source, start, end, policy);
            if (candidate.SourceToCurve <= maxError + 1e-8d && candidate.CurveToSource <= maxError + 1e-8d)
            { output.Add(candidate); return; }

            if (depth >= policy.MaximumRecursiveFitDepth)
            {
                straightFallback = true;
                for (int i = start + 1; i <= end; i++) output.Add(Straight(source, i - 1, i));
                return;
            }
            int split = MaximumErrorSplit(source, candidate, policy, start, end);
            if (split <= start || split >= end) split = start + (end - start) / 2;
            if (split <= start || split >= end) { straightFallback = true; output.Add(Straight(source, start, end)); return; }
            recursed = true; AddReason(reasons, split, GeometryAnchorReason.ErrorSplit);
            FitRange(edge, source, start, split, policy, roundaboutLike, depth + 1, reasons, output, ref recursed, ref straightFallback);
            FitRange(edge, source, split, end, policy, roundaboutLike, depth + 1, reasons, output, ref recursed, ref straightFallback);
        }

        private static RawSpan Candidate(LocalCoordinate[] source, int start, int end, TransportGeometryPolicy policy)
        {
            LocalCoordinate p0 = source[start], p3 = source[end];
            LocalCoordinate t0 = TransportGeometryMath.Unit(source[start], source[start + 1]);
            LocalCoordinate t1 = TransportGeometryMath.Unit(source[end - 1], source[end]);
            double chord = TransportGeometryMath.Distance(p0, p3), handle = chord / 3d;
            LocalCoordinate p1 = new LocalCoordinate(p0.X + t0.X * handle, p0.Z + t0.Z * handle);
            LocalCoordinate p2 = new LocalCoordinate(p3.X - t1.X * handle, p3.Z - t1.Z * handle);
            CubicBezierSpan temp = new CubicBezierSpan("tmp", "tmp", 0, p0, p1, p2, p3, start, end, 0d, 0d, false, false);
            IReadOnlyList<LocalCoordinate> flattened = TransportGeometryMath.Flatten(temp, policy.CurveValidationToleranceMeters);
            LocalCoordinate[] sourceRange = source.Skip(start).Take(end - start + 1).ToArray();
            TransportGeometryMath.MaximumBidirectionalError(sourceRange, flattened, out double stc, out double cts);
            bool straight = IsStraightCubic(p0, p1, p2, p3);
            return new RawSpan(start, end, p0, p1, p2, p3, stc, cts, straight, true);
        }

        private static RawSpan Straight(LocalCoordinate[] source, int start, int end)
        {
            LocalCoordinate p0 = source[start], p3 = source[end]; double dx = (p3.X - p0.X) / 3d, dz = (p3.Z - p0.Z) / 3d;
            return new RawSpan(start, end, p0, new LocalCoordinate(p0.X + dx, p0.Z + dz), new LocalCoordinate(p0.X + 2d * dx, p0.Z + 2d * dz), p3, 0d, 0d, true, false);
        }

        private static int MaximumErrorSplit(LocalCoordinate[] source, RawSpan span, TransportGeometryPolicy policy, int start, int end)
        {
            CubicBezierSpan temp = new CubicBezierSpan("tmp", "tmp", 0, span.P0, span.P1, span.P2, span.P3, start, end, 0d, 0d, false, false);
            IReadOnlyList<LocalCoordinate> flat = TransportGeometryMath.Flatten(temp, policy.CurveValidationToleranceMeters);
            double best = -1d; int index = -1;
            for (int i = start + 1; i < end; i++)
            {
                double d = TransportGeometryMath.PointPolylineDistance(source[i], flat);
                if (d > best + 1e-12d) { best = d; index = i; }
            }
            return index;
        }

        private static double MaximumDeviationFromRetained(LocalCoordinate[] source, IReadOnlyList<int> retained)
        {
            LocalCoordinate[] line = retained.Select(i => source[i]).ToArray(); double max = 0d;
            for (int i = 0; i < source.Length; i++) max = Math.Max(max, TransportGeometryMath.PointPolylineDistance(source[i], line));
            return max;
        }

        private static double HeadingErrorAtStart(LocalCoordinate[] source, IReadOnlyList<CubicBezierSpan> spans)
        {
            if (spans.Count == 0) return 0d; CubicBezierSpan s = spans[0];
            return TransportGeometryMath.HeadingDifferenceDegrees(TransportGeometryMath.HeadingDegrees(source[0], source[1]), TransportGeometryMath.HeadingDegrees(s.P0, s.P1));
        }
        private static double HeadingErrorAtEnd(LocalCoordinate[] source, IReadOnlyList<CubicBezierSpan> spans)
        {
            if (spans.Count == 0) return 0d; CubicBezierSpan s = spans[spans.Count - 1];
            return TransportGeometryMath.HeadingDifferenceDegrees(TransportGeometryMath.HeadingDegrees(source[source.Length - 2], source[source.Length - 1]), TransportGeometryMath.HeadingDegrees(s.P2, s.P3));
        }

        private static bool IsStraightCubic(LocalCoordinate p0, LocalCoordinate p1, LocalCoordinate p2, LocalCoordinate p3) => TransportGeometryMath.PointSegmentDistance(p1, p0, p3) <= 1e-9d && TransportGeometryMath.PointSegmentDistance(p2, p0, p3) <= 1e-9d;
        private static double EffectiveSimplificationTolerance(TransportGraphEdge e, TransportGeometryPolicy p, bool roundaboutLike) { double t = p.MaximumSimplificationDeviationMeters; if (IsRamp(e)) t *= p.RampToleranceMultiplier; if (roundaboutLike) t *= p.RoundaboutToleranceMultiplier; return t; }
        private static double EffectiveCurveTolerance(TransportGraphEdge e, TransportGeometryPolicy p, bool roundaboutLike) { double t = p.MaximumCurveErrorMeters; if (IsRamp(e)) t *= p.RampToleranceMultiplier; if (roundaboutLike) t *= p.RoundaboutToleranceMultiplier; return t; }
        private static bool IsRamp(TransportGraphEdge edge) { string c = edge.Classification ?? string.Empty; return c.EndsWith("_link", StringComparison.OrdinalIgnoreCase) || c.IndexOf("motorway_link", StringComparison.OrdinalIgnoreCase) >= 0 || c.IndexOf("trunk_link", StringComparison.OrdinalIgnoreCase) >= 0 || c.IndexOf("primary_link", StringComparison.OrdinalIgnoreCase) >= 0; }
        private static HashSet<long> FindRoundaboutLikeSourceWays(CanonicalTransportGraph graph)
        {
            HashSet<long> result = new HashSet<long>();
            foreach (IGrouping<long, TransportGraphEdge> group in graph.Edges.GroupBy(x => x.SourceWayId))
            {
                TransportGraphEdge[] edges = group.OrderBy(x => x.SplitOrdinal).ToArray();
                if (edges.Length == 0 || edges.Any(x => x.Oneway == TransportOnewayDirection.Bidirectional || x.Oneway == TransportOnewayDirection.Unspecified)) continue;
                if (edges.Any(x => StringComparer.Ordinal.Equals(x.FromNodeId, x.ToNodeId))) { result.Add(group.Key); continue; }
                Dictionary<string, int> degree = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (TransportGraphEdge e in edges) { if (!degree.ContainsKey(e.FromNodeId)) degree[e.FromNodeId] = 0; if (!degree.ContainsKey(e.ToNodeId)) degree[e.ToNodeId] = 0; degree[e.FromNodeId]++; degree[e.ToNodeId]++; }
                if (degree.Count > 1 && degree.Values.All(x => x == 2)) result.Add(group.Key);
            }
            return result;
        }
        private static void AddReason(IDictionary<int, GeometryAnchorReason> reasons, int index, GeometryAnchorReason reason) { GeometryAnchorReason existing; reasons.TryGetValue(index, out existing); reasons[index] = existing | reason; }
        private static TransportGeometryPreparationException Fail(TransportGeometryPreparationFailureKind kind, string message) => new TransportGeometryPreparationException(kind, message);

        private sealed class RawSpan
        {
            public RawSpan(int startIndex, int endIndex, LocalCoordinate p0, LocalCoordinate p1, LocalCoordinate p2, LocalCoordinate p3, double sourceToCurve, double curveToSource, bool isStraight, bool smoothJoinToPrevious)
            { StartIndex = startIndex; EndIndex = endIndex; P0 = p0; P1 = p1; P2 = p2; P3 = p3; SourceToCurve = sourceToCurve; CurveToSource = curveToSource; IsStraight = isStraight; SmoothJoinToPrevious = smoothJoinToPrevious; }
            public int StartIndex { get; } public int EndIndex { get; } public LocalCoordinate P0 { get; } public LocalCoordinate P1 { get; } public LocalCoordinate P2 { get; } public LocalCoordinate P3 { get; } public double SourceToCurve { get; } public double CurveToSource { get; } public bool IsStraight { get; } public bool SmoothJoinToPrevious { get; }
        }
    }
}
