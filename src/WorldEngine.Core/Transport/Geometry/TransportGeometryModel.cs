using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Transport.Geometry
{
    [Flags]
    public enum GeometryAnchorReason
    {
        None = 0,
        GraphEndpoint = 1 << 0,
        CurvatureExtremum = 1 << 1,
        SharpHeadingChange = 1 << 2,
        Inflection = 1 << 3,
        RampOrLink = 1 << 4,
        Roundabout = 1 << 5,
        Reversal = 1 << 6,
        ErrorSplit = 1 << 7,
        PolicyRequired = 1 << 8
    }

    public enum GeometryDispositionKind
    {
        Prepared = 0,
        Failed = 1
    }

    public enum GeometryDiagnosticSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    public sealed class TransportGeometryPolicy : IEquatable<TransportGeometryPolicy>
    {
        public TransportGeometryPolicy(
            double maximumSimplificationDeviationMeters = 1.0d,
            double maximumCurveErrorMeters = 1.0d,
            double curveValidationToleranceMeters = 0.05d,
            double curvatureAnchorThresholdDegrees = 35d,
            double junctionApproachHeadingToleranceDegrees = 5d,
            int maximumRecursiveFitDepth = 16,
            double rampToleranceMultiplier = 0.5d,
            double roundaboutToleranceMultiplier = 0.5d,
            string processingVersion = "geometry-preparation/2")
        {
            CheckFiniteNonNegative(maximumSimplificationDeviationMeters, nameof(maximumSimplificationDeviationMeters));
            CheckFiniteNonNegative(maximumCurveErrorMeters, nameof(maximumCurveErrorMeters));
            if (!Finite(curveValidationToleranceMeters) || curveValidationToleranceMeters <= 0d) throw new ArgumentOutOfRangeException(nameof(curveValidationToleranceMeters));
            if (!Finite(curvatureAnchorThresholdDegrees) || curvatureAnchorThresholdDegrees <= 0d || curvatureAnchorThresholdDegrees > 180d) throw new ArgumentOutOfRangeException(nameof(curvatureAnchorThresholdDegrees));
            if (!Finite(junctionApproachHeadingToleranceDegrees) || junctionApproachHeadingToleranceDegrees < 0d || junctionApproachHeadingToleranceDegrees > 180d) throw new ArgumentOutOfRangeException(nameof(junctionApproachHeadingToleranceDegrees));
            if (maximumRecursiveFitDepth <= 0 || maximumRecursiveFitDepth > 64) throw new ArgumentOutOfRangeException(nameof(maximumRecursiveFitDepth));
            if (!Finite(rampToleranceMultiplier) || rampToleranceMultiplier <= 0d || rampToleranceMultiplier > 1d) throw new ArgumentOutOfRangeException(nameof(rampToleranceMultiplier));
            if (!Finite(roundaboutToleranceMultiplier) || roundaboutToleranceMultiplier <= 0d || roundaboutToleranceMultiplier > 1d) throw new ArgumentOutOfRangeException(nameof(roundaboutToleranceMultiplier));
            if (string.IsNullOrWhiteSpace(processingVersion)) throw new ArgumentException("Geometry processing version is required.", nameof(processingVersion));
            MaximumSimplificationDeviationMeters = maximumSimplificationDeviationMeters;
            MaximumCurveErrorMeters = maximumCurveErrorMeters;
            CurveValidationToleranceMeters = curveValidationToleranceMeters;
            CurvatureAnchorThresholdDegrees = curvatureAnchorThresholdDegrees;
            JunctionApproachHeadingToleranceDegrees = junctionApproachHeadingToleranceDegrees;
            MaximumRecursiveFitDepth = maximumRecursiveFitDepth;
            RampToleranceMultiplier = rampToleranceMultiplier;
            RoundaboutToleranceMultiplier = roundaboutToleranceMultiplier;
            ProcessingVersion = processingVersion.Trim();
        }

        public double MaximumSimplificationDeviationMeters { get; }
        public double MaximumCurveErrorMeters { get; }
        public double CurveValidationToleranceMeters { get; }
        public double CurvatureAnchorThresholdDegrees { get; }
        public double JunctionApproachHeadingToleranceDegrees { get; }
        public int MaximumRecursiveFitDepth { get; }
        public double RampToleranceMultiplier { get; }
        public double RoundaboutToleranceMultiplier { get; }
        public string ProcessingVersion { get; }

        public string ToCanonicalMetadata()
        {
            return "geometryPolicy.version=" + Escape(ProcessingVersion) + "\n"
                + "maximumSimplificationDeviationMeters=" + MaximumSimplificationDeviationMeters.ToString("R", CultureInfo.InvariantCulture) + "\n"
                + "maximumCurveErrorMeters=" + MaximumCurveErrorMeters.ToString("R", CultureInfo.InvariantCulture) + "\n"
                + "curveValidationToleranceMeters=" + CurveValidationToleranceMeters.ToString("R", CultureInfo.InvariantCulture) + "\n"
                + "curvatureAnchorThresholdDegrees=" + CurvatureAnchorThresholdDegrees.ToString("R", CultureInfo.InvariantCulture) + "\n"
                + "junctionApproachHeadingToleranceDegrees=" + JunctionApproachHeadingToleranceDegrees.ToString("R", CultureInfo.InvariantCulture) + "\n"
                + "maximumRecursiveFitDepth=" + MaximumRecursiveFitDepth.ToString(CultureInfo.InvariantCulture) + "\n"
                + "rampToleranceMultiplier=" + RampToleranceMultiplier.ToString("R", CultureInfo.InvariantCulture) + "\n"
                + "roundaboutToleranceMultiplier=" + RoundaboutToleranceMultiplier.ToString("R", CultureInfo.InvariantCulture) + "\n";
        }

        public bool Equals(TransportGeometryPolicy? other) => other != null && StringComparer.Ordinal.Equals(ToCanonicalMetadata(), other.ToCanonicalMetadata());
        public override bool Equals(object? obj) => Equals(obj as TransportGeometryPolicy);
        public override int GetHashCode() => StableStringHash(ToCanonicalMetadata());
        private static int StableStringHash(string value) { unchecked { int hash = 17; for (int i = 0; i < value.Length; i++) hash = hash * 31 + value[i]; return hash; } }

        private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r");
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private static void CheckFiniteNonNegative(double value, string name) { if (!Finite(value) || value < 0d) throw new ArgumentOutOfRangeException(name); }
    }

    public sealed class GeometryAnchor : IEquatable<GeometryAnchor>
    {
        public GeometryAnchor(int sourceShapeIndex, LocalCoordinate coordinate, GeometryAnchorReason reasons)
        {
            if (sourceShapeIndex < 0) throw new ArgumentOutOfRangeException(nameof(sourceShapeIndex));
            if (reasons == GeometryAnchorReason.None) throw new ArgumentException("Geometry anchor must carry an explicit reason.", nameof(reasons));
            SourceShapeIndex = sourceShapeIndex;
            Coordinate = coordinate;
            Reasons = reasons;
        }
        public int SourceShapeIndex { get; }
        public LocalCoordinate Coordinate { get; }
        public GeometryAnchorReason Reasons { get; }
        public bool Equals(GeometryAnchor? other) => other != null && SourceShapeIndex == other.SourceShapeIndex && Coordinate.Equals(other.Coordinate) && Reasons == other.Reasons;
        public override bool Equals(object? obj) => Equals(obj as GeometryAnchor);
        public override int GetHashCode() { unchecked { return ((SourceShapeIndex * 397) ^ Coordinate.GetHashCode()) * 397 ^ Reasons.GetHashCode(); } }
    }

    public sealed class CubicBezierSpan : IEquatable<CubicBezierSpan>
    {
        public CubicBezierSpan(string stableId, string parentGraphEdgeId, int ordinal, LocalCoordinate p0, LocalCoordinate p1, LocalCoordinate p2, LocalCoordinate p3, int sourceStartIndex, int sourceEndIndex, double maximumSourceToCurveErrorMeters, double maximumCurveToSourceErrorMeters, bool isStraight, bool smoothJoinToPrevious)
        {
            if (string.IsNullOrWhiteSpace(stableId)) throw new ArgumentException("Curve span ID is required.", nameof(stableId));
            if (string.IsNullOrWhiteSpace(parentGraphEdgeId)) throw new ArgumentException("Parent graph edge ID is required.", nameof(parentGraphEdgeId));
            if (ordinal < 0) throw new ArgumentOutOfRangeException(nameof(ordinal));
            if (sourceStartIndex < 0 || sourceEndIndex <= sourceStartIndex) throw new ArgumentOutOfRangeException(nameof(sourceStartIndex));
            CheckMetric(maximumSourceToCurveErrorMeters, nameof(maximumSourceToCurveErrorMeters));
            CheckMetric(maximumCurveToSourceErrorMeters, nameof(maximumCurveToSourceErrorMeters));
            StableId = stableId.Trim(); ParentGraphEdgeId = parentGraphEdgeId.Trim(); Ordinal = ordinal;
            P0 = p0; P1 = p1; P2 = p2; P3 = p3;
            SourceStartIndex = sourceStartIndex; SourceEndIndex = sourceEndIndex;
            MaximumSourceToCurveErrorMeters = maximumSourceToCurveErrorMeters;
            MaximumCurveToSourceErrorMeters = maximumCurveToSourceErrorMeters;
            IsStraight = isStraight; SmoothJoinToPrevious = smoothJoinToPrevious;
        }
        public string StableId { get; }
        public string ParentGraphEdgeId { get; }
        public int Ordinal { get; }
        public LocalCoordinate P0 { get; }
        public LocalCoordinate P1 { get; }
        public LocalCoordinate P2 { get; }
        public LocalCoordinate P3 { get; }
        public int SourceStartIndex { get; }
        public int SourceEndIndex { get; }
        public double MaximumSourceToCurveErrorMeters { get; }
        public double MaximumCurveToSourceErrorMeters { get; }
        public bool IsStraight { get; }
        public bool SmoothJoinToPrevious { get; }
        public bool Equals(CubicBezierSpan? o) => o != null && StableId == o.StableId && ParentGraphEdgeId == o.ParentGraphEdgeId && Ordinal == o.Ordinal && P0 == o.P0 && P1 == o.P1 && P2 == o.P2 && P3 == o.P3 && SourceStartIndex == o.SourceStartIndex && SourceEndIndex == o.SourceEndIndex && MaximumSourceToCurveErrorMeters.Equals(o.MaximumSourceToCurveErrorMeters) && MaximumCurveToSourceErrorMeters.Equals(o.MaximumCurveToSourceErrorMeters) && IsStraight == o.IsStraight && SmoothJoinToPrevious == o.SmoothJoinToPrevious;
        public override bool Equals(object? obj) => Equals(obj as CubicBezierSpan);
        public override int GetHashCode() { unchecked { int hash = 17; for (int i = 0; i < StableId.Length; i++) hash = hash * 31 + StableId[i]; return hash; } }
        private static void CheckMetric(double v, string name) { if (double.IsNaN(v) || double.IsInfinity(v) || v < 0d) throw new ArgumentOutOfRangeException(name); }
    }

    public sealed class TransportGeometryEdge
    {
        private readonly GeometryAnchor[] _anchors;
        private readonly CubicBezierSpan[] _spans;
        private readonly long[] _sourceRelationIds;
        public TransportGeometryEdge(string graphEdgeId, long sourceWayId, string fromNodeId, string toNodeId, TransportGraphNetworkFamily networkFamily, TransportModeClass modes, TransportOnewayDirection oneway, string classification, bool isBridge, bool isTunnel, int? layer, string covered, string location, bool boundaryClipped, int originalShapePointCount, IEnumerable<GeometryAnchor> anchors, IEnumerable<CubicBezierSpan> spans, double maximumSimplificationDeviationMeters, double maximumSourceToCurveErrorMeters, double maximumCurveToSourceErrorMeters, double startHeadingErrorDegrees, double endHeadingErrorDegrees, GeometryDispositionKind disposition, string dispositionReason, IEnumerable<long>? sourceRelationIds = null)
        {
            if (string.IsNullOrWhiteSpace(graphEdgeId) || string.IsNullOrWhiteSpace(fromNodeId) || string.IsNullOrWhiteSpace(toNodeId)) throw new ArgumentException("Geometry edge topology identity is required.");
            if (sourceWayId <= 0) throw new ArgumentOutOfRangeException(nameof(sourceWayId));
            if (originalShapePointCount < 2) throw new ArgumentOutOfRangeException(nameof(originalShapePointCount));
            GraphEdgeId = graphEdgeId.Trim(); SourceWayId = sourceWayId; FromNodeId = fromNodeId.Trim(); ToNodeId = toNodeId.Trim(); NetworkFamily = networkFamily; Modes = modes; Oneway = oneway; Classification = classification ?? string.Empty; IsBridge = isBridge; IsTunnel = isTunnel; Layer = layer; Covered = covered ?? string.Empty; Location = location ?? string.Empty; BoundaryClipped = boundaryClipped; OriginalShapePointCount = originalShapePointCount;
            _anchors = (anchors ?? throw new ArgumentNullException(nameof(anchors))).OrderBy(x => x.SourceShapeIndex).ToArray();
            _spans = (spans ?? throw new ArgumentNullException(nameof(spans))).OrderBy(x => x.Ordinal).ToArray();
            _sourceRelationIds = (sourceRelationIds ?? Array.Empty<long>()).Distinct().OrderBy(x => x).ToArray();
            Anchors = Array.AsReadOnly(_anchors); Spans = Array.AsReadOnly(_spans); SourceRelationIds = Array.AsReadOnly(_sourceRelationIds);
            CheckMetric(maximumSimplificationDeviationMeters, nameof(maximumSimplificationDeviationMeters)); CheckMetric(maximumSourceToCurveErrorMeters, nameof(maximumSourceToCurveErrorMeters)); CheckMetric(maximumCurveToSourceErrorMeters, nameof(maximumCurveToSourceErrorMeters)); CheckMetric(startHeadingErrorDegrees, nameof(startHeadingErrorDegrees)); CheckMetric(endHeadingErrorDegrees, nameof(endHeadingErrorDegrees));
            MaximumSimplificationDeviationMeters = maximumSimplificationDeviationMeters; MaximumSourceToCurveErrorMeters = maximumSourceToCurveErrorMeters; MaximumCurveToSourceErrorMeters = maximumCurveToSourceErrorMeters; StartHeadingErrorDegrees = startHeadingErrorDegrees; EndHeadingErrorDegrees = endHeadingErrorDegrees; Disposition = disposition; DispositionReason = dispositionReason ?? string.Empty;
        }
        public string GraphEdgeId { get; }
        public long SourceWayId { get; }
        public string FromNodeId { get; }
        public string ToNodeId { get; }
        public TransportGraphNetworkFamily NetworkFamily { get; }
        public TransportModeClass Modes { get; }
        public TransportOnewayDirection Oneway { get; }
        public string Classification { get; }
        public bool IsBridge { get; }
        public bool IsTunnel { get; }
        public int? Layer { get; }
        public string Covered { get; }
        public string Location { get; }
        public bool BoundaryClipped { get; }
        public int OriginalShapePointCount { get; }
        public IReadOnlyList<GeometryAnchor> Anchors { get; }
        public IReadOnlyList<CubicBezierSpan> Spans { get; }
        public IReadOnlyList<long> SourceRelationIds { get; }
        public double MaximumSimplificationDeviationMeters { get; }
        public double MaximumSourceToCurveErrorMeters { get; }
        public double MaximumCurveToSourceErrorMeters { get; }
        public double StartHeadingErrorDegrees { get; }
        public double EndHeadingErrorDegrees { get; }
        public GeometryDispositionKind Disposition { get; }
        public string DispositionReason { get; }
        public int RetainedAnchorCount => _anchors.Length;
        private static void CheckMetric(double v, string name) { if (double.IsNaN(v) || double.IsInfinity(v) || v < 0d) throw new ArgumentOutOfRangeException(name); }
    }

    public sealed class TransportGeometryDiagnostic
    {
        public TransportGeometryDiagnostic(GeometryDiagnosticSeverity severity, string code, string graphEdgeId, string message)
        { Severity = severity; Code = code ?? string.Empty; GraphEdgeId = graphEdgeId ?? string.Empty; Message = message ?? string.Empty; }
        public GeometryDiagnosticSeverity Severity { get; }
        public string Code { get; }
        public string GraphEdgeId { get; }
        public string Message { get; }
    }

    public sealed class TransportGeometryReport
    {
        private readonly TransportGeometryDiagnostic[] _diagnostics;
        public TransportGeometryReport(int sourceGraphEdgeCount, int geometryEdgeCount, int originalShapePointCount, int retainedAnchorCount, double sourceLengthMeters, double preparedLengthMeters, double maximumSimplificationDeviationMeters, double maximumSourceToCurveErrorMeters, double maximumCurveToSourceErrorMeters, int recursiveSplitEdgeCount, int straightFallbackEdgeCount, int roundaboutEdgeCount, int rampEdgeCount, int failedEdgeCount, IEnumerable<TransportGeometryDiagnostic> diagnostics)
        {
            if (sourceGraphEdgeCount < 0 || geometryEdgeCount < 0 || originalShapePointCount < 0 || retainedAnchorCount < 0 || recursiveSplitEdgeCount < 0 || straightFallbackEdgeCount < 0 || roundaboutEdgeCount < 0 || rampEdgeCount < 0 || failedEdgeCount < 0) throw new ArgumentOutOfRangeException(nameof(sourceGraphEdgeCount));
            CheckMetric(sourceLengthMeters, nameof(sourceLengthMeters)); CheckMetric(preparedLengthMeters, nameof(preparedLengthMeters)); CheckMetric(maximumSimplificationDeviationMeters, nameof(maximumSimplificationDeviationMeters)); CheckMetric(maximumSourceToCurveErrorMeters, nameof(maximumSourceToCurveErrorMeters)); CheckMetric(maximumCurveToSourceErrorMeters, nameof(maximumCurveToSourceErrorMeters));
            SourceGraphEdgeCount = sourceGraphEdgeCount; GeometryEdgeCount = geometryEdgeCount; OriginalShapePointCount = originalShapePointCount; RetainedAnchorCount = retainedAnchorCount; SourceLengthMeters = sourceLengthMeters; PreparedLengthMeters = preparedLengthMeters; MaximumSimplificationDeviationMeters = maximumSimplificationDeviationMeters; MaximumSourceToCurveErrorMeters = maximumSourceToCurveErrorMeters; MaximumCurveToSourceErrorMeters = maximumCurveToSourceErrorMeters; RecursiveSplitEdgeCount = recursiveSplitEdgeCount; StraightFallbackEdgeCount = straightFallbackEdgeCount; RoundaboutEdgeCount = roundaboutEdgeCount; RampEdgeCount = rampEdgeCount; FailedEdgeCount = failedEdgeCount;
            _diagnostics = (diagnostics ?? Array.Empty<TransportGeometryDiagnostic>()).OrderBy(x => (int)x.Severity).ThenBy(x => x.Code, StringComparer.Ordinal).ThenBy(x => x.GraphEdgeId, StringComparer.Ordinal).ThenBy(x => x.Message, StringComparer.Ordinal).ToArray(); Diagnostics = Array.AsReadOnly(_diagnostics);
        }
        public int SourceGraphEdgeCount { get; }
        public int GeometryEdgeCount { get; }
        public int OriginalShapePointCount { get; }
        public int RetainedAnchorCount { get; }
        public double ReductionPercent => OriginalShapePointCount == 0 ? 0d : Math.Max(0d, 100d * (OriginalShapePointCount - RetainedAnchorCount) / OriginalShapePointCount);
        public double SourceLengthMeters { get; }
        public double PreparedLengthMeters { get; }
        public double MaximumSimplificationDeviationMeters { get; }
        public double MaximumSourceToCurveErrorMeters { get; }
        public double MaximumCurveToSourceErrorMeters { get; }
        public int RecursiveSplitEdgeCount { get; }
        public int StraightFallbackEdgeCount { get; }
        public int RoundaboutEdgeCount { get; }
        public int RampEdgeCount { get; }
        public int FailedEdgeCount { get; }
        public IReadOnlyList<TransportGeometryDiagnostic> Diagnostics { get; }
        private static void CheckMetric(double v, string name) { if (double.IsNaN(v) || double.IsInfinity(v) || v < 0d) throw new ArgumentOutOfRangeException(name); }
    }

    public sealed class TransportGeometryPlan
    {
        private readonly TransportGeometryEdge[] _edges;
        public TransportGeometryPlan(string coordinateContextMetadata, string sourceGraphIdentity, TransportGeometryPolicy policy, IEnumerable<TransportGeometryEdge> edges, TransportGeometryReport report)
        {
            if (string.IsNullOrWhiteSpace(coordinateContextMetadata) || string.IsNullOrWhiteSpace(sourceGraphIdentity)) throw new ArgumentException("Geometry plan source identity is required.");
            CoordinateContextMetadata = coordinateContextMetadata; SourceGraphIdentity = sourceGraphIdentity.Trim(); Policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _edges = (edges ?? throw new ArgumentNullException(nameof(edges))).OrderBy(x => x.GraphEdgeId, StringComparer.Ordinal).ToArray(); Edges = Array.AsReadOnly(_edges); Report = report ?? throw new ArgumentNullException(nameof(report));
        }
        public string CoordinateContextMetadata { get; }
        public string SourceGraphIdentity { get; }
        public TransportGeometryPolicy Policy { get; }
        public IReadOnlyList<TransportGeometryEdge> Edges { get; }
        public TransportGeometryReport Report { get; }
        public TransportGeometryEdge GetEdge(string graphEdgeId) => _edges.First(x => StringComparer.Ordinal.Equals(x.GraphEdgeId, graphEdgeId));
        public string ToCanonicalMetadata()
        {
            StringBuilder b = new StringBuilder();
            b.Append("transportGeometry.schema=transport-geometry/1\n").Append(Policy.ToCanonicalMetadata()).Append("coordinateContext=").Append(E(CoordinateContextMetadata)).Append('\n').Append("sourceGraphIdentity=").Append(E(SourceGraphIdentity)).Append('\n');
            foreach (TransportGeometryEdge e in _edges)
            {
                b.Append("edge|").Append(E(e.GraphEdgeId)).Append('|').Append(e.SourceWayId.ToString(CultureInfo.InvariantCulture)).Append('|').Append(E(e.FromNodeId)).Append('|').Append(E(e.ToNodeId)).Append('|').Append((int)e.NetworkFamily).Append('|').Append((int)e.Modes).Append('|').Append((int)e.Oneway).Append('|').Append(E(e.Classification)).Append('|').Append(e.IsBridge ? 1 : 0).Append('|').Append(e.IsTunnel ? 1 : 0).Append('|').Append(e.Layer.HasValue ? e.Layer.Value.ToString(CultureInfo.InvariantCulture) : string.Empty).Append('|').Append(E(e.Covered)).Append('|').Append(E(e.Location)).Append('|').Append(e.BoundaryClipped ? 1 : 0).Append('|').Append(e.OriginalShapePointCount).Append('|').Append(e.MaximumSimplificationDeviationMeters.ToString("R", CultureInfo.InvariantCulture)).Append('|').Append(e.MaximumSourceToCurveErrorMeters.ToString("R", CultureInfo.InvariantCulture)).Append('|').Append(e.MaximumCurveToSourceErrorMeters.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
                foreach (GeometryAnchor a in e.Anchors) b.Append("anchor|").Append(E(e.GraphEdgeId)).Append('|').Append(a.SourceShapeIndex).Append('|').Append(a.Coordinate.X.ToString("R", CultureInfo.InvariantCulture)).Append('|').Append(a.Coordinate.Z.ToString("R", CultureInfo.InvariantCulture)).Append('|').Append((int)a.Reasons).Append('\n');
                foreach (CubicBezierSpan s in e.Spans) b.Append("span|").Append(E(s.StableId)).Append('|').Append(s.Ordinal).Append('|').Append(P(s.P0)).Append('|').Append(P(s.P1)).Append('|').Append(P(s.P2)).Append('|').Append(P(s.P3)).Append('|').Append(s.SourceStartIndex).Append('|').Append(s.SourceEndIndex).Append('|').Append(s.MaximumSourceToCurveErrorMeters.ToString("R", CultureInfo.InvariantCulture)).Append('|').Append(s.MaximumCurveToSourceErrorMeters.ToString("R", CultureInfo.InvariantCulture)).Append('|').Append(s.IsStraight ? 1 : 0).Append('|').Append(s.SmoothJoinToPrevious ? 1 : 0).Append('\n');
            }
            return b.ToString();
        }
        private static string P(LocalCoordinate p) => p.X.ToString("R", CultureInfo.InvariantCulture) + "," + p.Z.ToString("R", CultureInfo.InvariantCulture);
        private static string E(string s) => (s ?? string.Empty).Replace("\\", "\\\\").Replace("|", "\\|").Replace("\r", "\\r").Replace("\n", "\\n");
    }
}
