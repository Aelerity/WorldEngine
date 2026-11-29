using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Transport.Geometry
{
    internal static class TransportGeometryMath
    {
        internal const double CoordinateToleranceMeters = 1e-7d;
        private const double CrossingGridMeters = 256d;

        internal static double Distance(LocalCoordinate a, LocalCoordinate b)
        { double dx = a.X - b.X, dz = a.Z - b.Z; return Math.Sqrt(dx * dx + dz * dz); }

        internal static double PolylineLength(IReadOnlyList<LocalCoordinate> points)
        { double total = 0d; for (int i = 1; i < points.Count; i++) total += Distance(points[i - 1], points[i]); return total; }

        internal static double PointSegmentDistance(LocalCoordinate p, LocalCoordinate a, LocalCoordinate b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            if (l2 <= CoordinateToleranceMeters * CoordinateToleranceMeters) return Distance(p, a);
            double t = ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2;
            if (t < 0d) t = 0d; else if (t > 1d) t = 1d;
            return Distance(p, new LocalCoordinate(a.X + dx * t, a.Z + dz * t));
        }

        internal static double PointPolylineDistance(LocalCoordinate p, IReadOnlyList<LocalCoordinate> line)
        {
            if (line.Count == 0) return double.PositiveInfinity;
            if (line.Count == 1) return Distance(p, line[0]);
            double best = double.PositiveInfinity;
            for (int i = 1; i < line.Count; i++) best = Math.Min(best, PointSegmentDistance(p, line[i - 1], line[i]));
            return best;
        }

        internal static LocalCoordinate Evaluate(CubicBezierSpan s, double t)
        {
            double u = 1d - t, uu = u * u, tt = t * t;
            double b0 = uu * u, b1 = 3d * uu * t, b2 = 3d * u * tt, b3 = tt * t;
            return new LocalCoordinate(b0 * s.P0.X + b1 * s.P1.X + b2 * s.P2.X + b3 * s.P3.X, b0 * s.P0.Z + b1 * s.P1.Z + b2 * s.P2.Z + b3 * s.P3.Z);
        }

        internal static IReadOnlyList<LocalCoordinate> Flatten(CubicBezierSpan span, double tolerance)
        {
            List<LocalCoordinate> points = new List<LocalCoordinate> { span.P0 };
            FlattenRecursive(span.P0, span.P1, span.P2, span.P3, tolerance, 0, points);
            return points;
        }

        private static void FlattenRecursive(LocalCoordinate p0, LocalCoordinate p1, LocalCoordinate p2, LocalCoordinate p3, double tolerance, int depth, List<LocalCoordinate> output)
        {
            double flat = Math.Max(PointSegmentDistance(p1, p0, p3), PointSegmentDistance(p2, p0, p3));
            if (flat <= tolerance || depth >= 20)
            { output.Add(p3); return; }
            LocalCoordinate p01 = Mid(p0, p1), p12 = Mid(p1, p2), p23 = Mid(p2, p3);
            LocalCoordinate p012 = Mid(p01, p12), p123 = Mid(p12, p23), p0123 = Mid(p012, p123);
            FlattenRecursive(p0, p01, p012, p0123, tolerance, depth + 1, output);
            FlattenRecursive(p0123, p123, p23, p3, tolerance, depth + 1, output);
        }

        internal static List<LocalCoordinate> FlattenEdge(TransportGeometryEdge edge, double tolerance)
        {
            List<LocalCoordinate> result = new List<LocalCoordinate>();
            foreach (CubicBezierSpan span in edge.Spans.OrderBy(x => x.Ordinal))
            {
                IReadOnlyList<LocalCoordinate> flattened = Flatten(span, tolerance);
                if (result.Count == 0) result.AddRange(flattened);
                else for (int i = 1; i < flattened.Count; i++) result.Add(flattened[i]);
            }
            return result;
        }

        internal static double MaximumBidirectionalError(IReadOnlyList<LocalCoordinate> source, IReadOnlyList<LocalCoordinate> prepared, out double sourceToPrepared, out double preparedToSource)
        {
            sourceToPrepared = 0d; preparedToSource = 0d;
            for (int i = 0; i < source.Count; i++) sourceToPrepared = Math.Max(sourceToPrepared, PointPolylineDistance(source[i], prepared));
            for (int i = 1; i < source.Count; i++) sourceToPrepared = Math.Max(sourceToPrepared, PointPolylineDistance(Mid(source[i - 1], source[i]), prepared));
            for (int i = 0; i < prepared.Count; i++) preparedToSource = Math.Max(preparedToSource, PointPolylineDistance(prepared[i], source));
            for (int i = 1; i < prepared.Count; i++) preparedToSource = Math.Max(preparedToSource, PointPolylineDistance(Mid(prepared[i - 1], prepared[i]), source));
            return Math.Max(sourceToPrepared, preparedToSource);
        }

        internal static double HeadingDegrees(LocalCoordinate a, LocalCoordinate b) => Math.Atan2(b.X - a.X, b.Z - a.Z) * 180d / Math.PI;
        internal static double HeadingDifferenceDegrees(double a, double b)
        { double d = Math.Abs(a - b) % 360d; return d > 180d ? 360d - d : d; }

        internal static double SignedTurnDegrees(LocalCoordinate a, LocalCoordinate b, LocalCoordinate c)
        {
            double ux = b.X - a.X, uz = b.Z - a.Z, vx = c.X - b.X, vz = c.Z - b.Z;
            double lu = Math.Sqrt(ux * ux + uz * uz), lv = Math.Sqrt(vx * vx + vz * vz);
            if (lu <= CoordinateToleranceMeters || lv <= CoordinateToleranceMeters) return 0d;
            double cross = ux * vz - uz * vx, dot = ux * vx + uz * vz;
            return Math.Atan2(cross, dot) * 180d / Math.PI;
        }

        internal static LocalCoordinate Unit(LocalCoordinate from, LocalCoordinate to)
        {
            double dx = to.X - from.X, dz = to.Z - from.Z, len = Math.Sqrt(dx * dx + dz * dz);
            if (len <= CoordinateToleranceMeters) return new LocalCoordinate(0d, 0d);
            return new LocalCoordinate(dx / len, dz / len);
        }

        internal static bool SegmentsIntersect(LocalCoordinate a, LocalCoordinate b, LocalCoordinate c, LocalCoordinate d)
        {
            if (Math.Max(a.X, b.X) + CoordinateToleranceMeters < Math.Min(c.X, d.X) || Math.Max(c.X, d.X) + CoordinateToleranceMeters < Math.Min(a.X, b.X) || Math.Max(a.Z, b.Z) + CoordinateToleranceMeters < Math.Min(c.Z, d.Z) || Math.Max(c.Z, d.Z) + CoordinateToleranceMeters < Math.Min(a.Z, b.Z)) return false;
            double o1 = Orient(a, b, c), o2 = Orient(a, b, d), o3 = Orient(c, d, a), o4 = Orient(c, d, b);
            double eps = CoordinateToleranceMeters;
            if (((o1 > eps && o2 < -eps) || (o1 < -eps && o2 > eps)) && ((o3 > eps && o4 < -eps) || (o3 < -eps && o4 > eps))) return true;
            return Math.Abs(o1) <= eps && OnSegment(a, b, c) || Math.Abs(o2) <= eps && OnSegment(a, b, d) || Math.Abs(o3) <= eps && OnSegment(c, d, a) || Math.Abs(o4) <= eps && OnSegment(c, d, b);
        }

        internal static HashSet<string> CrossingSignature(CanonicalTransportGraph graph, Func<TransportGraphEdge, IReadOnlyList<LocalCoordinate>> geometry)
        {
            List<IndexedSegment> segments = new List<IndexedSegment>();
            foreach (TransportGraphEdge edge in graph.Edges)
            {
                IReadOnlyList<LocalCoordinate> line = geometry(edge);
                for (int i = 1; i < line.Count; i++) if (Distance(line[i - 1], line[i]) > CoordinateToleranceMeters) segments.Add(new IndexedSegment(edge, i - 1, line[i - 1], line[i]));
            }
            return CrossingSignature(segments);
        }

        internal static HashSet<string> CrossingSignature(CanonicalTransportGraph graph, TransportGeometryPlan plan)
        {
            Dictionary<string, TransportGeometryEdge> byId = plan.Edges.ToDictionary(x => x.GraphEdgeId, StringComparer.Ordinal);
            return CrossingSignature(graph, edge => FlattenEdge(byId[edge.StableId], plan.Policy.CurveValidationToleranceMeters));
        }

        private static HashSet<string> CrossingSignature(IReadOnlyList<IndexedSegment> segments)
        {
            Dictionary<string, List<int>> cells = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < segments.Count; i++)
            {
                foreach (string key in SegmentCells(segments[i].A, segments[i].B))
                { List<int>? list; if (!cells.TryGetValue(key, out list) || list == null) { list = new List<int>(); cells[key] = list; } list.Add(i); }
            }
            HashSet<string> checkedPairs = new HashSet<string>(StringComparer.Ordinal), result = new HashSet<string>(StringComparer.Ordinal);
            foreach (string key in cells.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                int[] ids = cells[key].Distinct().OrderBy(x => x).ToArray();
                for (int i = 0; i < ids.Length; i++) for (int j = i + 1; j < ids.Length; j++)
                {
                    IndexedSegment a = segments[ids[i]], b = segments[ids[j]];
                    if (StringComparer.Ordinal.Equals(a.Edge.StableId, b.Edge.StableId)) continue;
                    string pair = Pair(a.Edge.StableId, b.Edge.StableId);
                    string segmentPair = ids[i].ToString(CultureInfo.InvariantCulture) + ":" + ids[j].ToString(CultureInfo.InvariantCulture);
                    if (!checkedPairs.Add(segmentPair)) continue;
                    if (SegmentsIntersect(a.A, a.B, b.A, b.B) && !ExpectedSharedEndpointTouch(a, b)) result.Add(pair);
                }
            }
            return result;
        }

        internal static bool HasSelfIntersection(IReadOnlyList<LocalCoordinate> line, bool closed)
        {
            for (int i = 1; i < line.Count; i++) for (int j = i + 2; j < line.Count; j++)
            {
                if (closed && i == 1 && j == line.Count - 1) continue;
                if (SegmentsIntersect(line[i - 1], line[i], line[j - 1], line[j])) return true;
            }
            return false;
        }

        private static bool ExpectedSharedEndpointTouch(IndexedSegment a, IndexedSegment b)
        {
            LocalCoordinate? shared = null;
            if (StringComparer.Ordinal.Equals(a.Edge.FromNodeId, b.Edge.FromNodeId)) shared = a.Edge.Shape[0].Coordinate;
            else if (StringComparer.Ordinal.Equals(a.Edge.FromNodeId, b.Edge.ToNodeId)) shared = a.Edge.Shape[0].Coordinate;
            else if (StringComparer.Ordinal.Equals(a.Edge.ToNodeId, b.Edge.FromNodeId)) shared = a.Edge.Shape[a.Edge.Shape.Count - 1].Coordinate;
            else if (StringComparer.Ordinal.Equals(a.Edge.ToNodeId, b.Edge.ToNodeId)) shared = a.Edge.Shape[a.Edge.Shape.Count - 1].Coordinate;
            if (!shared.HasValue) return false;
            LocalCoordinate p = shared.Value;
            bool aTouches = Distance(a.A, p) <= CoordinateToleranceMeters || Distance(a.B, p) <= CoordinateToleranceMeters;
            bool bTouches = Distance(b.A, p) <= CoordinateToleranceMeters || Distance(b.B, p) <= CoordinateToleranceMeters;
            return aTouches && bTouches;
        }
        private static string Pair(string a, string b) => StringComparer.Ordinal.Compare(a, b) <= 0 ? a + "\u001f" + b : b + "\u001f" + a;
        private static LocalCoordinate Mid(LocalCoordinate a, LocalCoordinate b) => new LocalCoordinate((a.X + b.X) * 0.5d, (a.Z + b.Z) * 0.5d);
        private static double Orient(LocalCoordinate a, LocalCoordinate b, LocalCoordinate c) => (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);
        private static bool OnSegment(LocalCoordinate a, LocalCoordinate b, LocalCoordinate p) => p.X >= Math.Min(a.X, b.X) - CoordinateToleranceMeters && p.X <= Math.Max(a.X, b.X) + CoordinateToleranceMeters && p.Z >= Math.Min(a.Z, b.Z) - CoordinateToleranceMeters && p.Z <= Math.Max(a.Z, b.Z) + CoordinateToleranceMeters;

        private static IEnumerable<string> SegmentCells(LocalCoordinate a, LocalCoordinate b)
        {
            int x = Cell(a.X), z = Cell(a.Z); double dx = b.X - a.X, dz = b.Z - a.Z;
            if (Math.Abs(dx) <= CoordinateToleranceMeters) dx = 0d; if (Math.Abs(dz) <= CoordinateToleranceMeters) dz = 0d;
            int endX = dx == 0d ? x : Cell(b.X), endZ = dz == 0d ? z : Cell(b.Z);
            HashSet<string> emitted = new HashSet<string>(StringComparer.Ordinal); string start = Key(x, z); emitted.Add(start); yield return start; if (x == endX && z == endZ) yield break;
            int stepX = dx > 0d ? 1 : dx < 0d ? -1 : 0, stepZ = dz > 0d ? 1 : dz < 0d ? -1 : 0;
            double tDeltaX = stepX == 0 ? double.PositiveInfinity : CrossingGridMeters / Math.Abs(dx), tDeltaZ = stepZ == 0 ? double.PositiveInfinity : CrossingGridMeters / Math.Abs(dz);
            double bx = stepX > 0 ? (x + 1) * CrossingGridMeters : x * CrossingGridMeters, bz = stepZ > 0 ? (z + 1) * CrossingGridMeters : z * CrossingGridMeters;
            double tMaxX = stepX == 0 ? double.PositiveInfinity : (bx - a.X) / dx, tMaxZ = stepZ == 0 ? double.PositiveInfinity : (bz - a.Z) / dz;
            if (tMaxX < 0d && tMaxX > -1e-12d) tMaxX = 0d; if (tMaxZ < 0d && tMaxZ > -1e-12d) tMaxZ = 0d;
            int guard = 0, max = checked(Math.Abs(endX - x) + Math.Abs(endZ - z) + 8);
            while ((x != endX || z != endZ) && guard++ < max)
            {
                // Keep this geometry broad-phase traversal behavior aligned with
                // the accepted 13A crossing walker. A straight segment is
                // monotone on each axis, so after an axis reaches its endpoint
                // cell it must not step past that cell while the other axis
                // catches up. Near a grid boundary, floating-point ordering can
                // otherwise overshoot the endpoint cell and never recover.
                bool canStepX = stepX != 0 && x != endX;
                bool canStepZ = stepZ != 0 && z != endZ;
                double activeTMaxX = canStepX ? tMaxX : double.PositiveInfinity;
                double activeTMaxZ = canStepZ ? tMaxZ : double.PositiveInfinity;

                if (Math.Abs(activeTMaxX - activeTMaxZ) <= 1e-12d)
                {
                    int nx = canStepX ? x + stepX : x;
                    int nz = canStepZ ? z + stepZ : z;
                    if (canStepX)
                    {
                        string k = Key(nx, z);
                        if (emitted.Add(k)) yield return k;
                    }
                    if (canStepZ)
                    {
                        string k = Key(x, nz);
                        if (emitted.Add(k)) yield return k;
                    }
                    x = nx;
                    z = nz;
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
                string key = Key(x, z);
                if (emitted.Add(key)) yield return key;
            }
            if (x != endX || z != endZ) throw new InvalidOperationException("Geometry spatial-index traversal failed deterministically.");
        }
        private static int Cell(double v) => (int)Math.Floor(v / CrossingGridMeters);
        private static string Key(int x, int z) => x.ToString(CultureInfo.InvariantCulture) + ":" + z.ToString(CultureInfo.InvariantCulture);

        private sealed class IndexedSegment
        {
            public IndexedSegment(TransportGraphEdge edge, int ordinal, LocalCoordinate a, LocalCoordinate b) { Edge = edge; Ordinal = ordinal; A = a; B = b; }
            public TransportGraphEdge Edge { get; }
            public int Ordinal { get; }
            public LocalCoordinate A { get; }
            public LocalCoordinate B { get; }
        }
    }
}
