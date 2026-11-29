using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// Keep-clear corridors along planned networks: each curve is buffered by half its width plus
    /// <see cref="ClearanceMetres"/>, so no tree stands on the network or brushes its edge. Roads
    /// use <see cref="Roads"/>; paths and rail add theirs with one <see cref="Curves"/> call.
    /// </summary>
    public static class NetworkCorridors
    {
        /// <summary>Metres kept free of trees beyond each edge of a network.</summary>
        public const double ClearanceMetres = 3d;

        /// <summary>Width assumed for a road type the catalogue does not list.</summary>
        public const double UnknownWidthMetres = 16d;

        /// <summary>Longest straight piece a curve is cut into; short enough that the pieces stay within centimetres of a road curve.</summary>
        private const double StepMetres = 4d;

        /// <summary>The corridors of every road submission, each as wide as its catalogue road type.</summary>
        public static KeepClear Roads(RoadsPlan roads, RoadCatalogue catalogue)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            if (catalogue == null) throw new ArgumentNullException(nameof(catalogue));
            Dictionary<string, double> widths = catalogue.Types.ToDictionary(t => t.PrefabId, t => t.WidthMeters, StringComparer.Ordinal);
            return Curves("roads", roads.Submissions.Select(s =>
                (s.Start, s.Control1, s.Control2, s.End, widths.TryGetValue(s.PrefabId, out double w) && w > 0 ? w : UnknownWidthMetres)));
        }

        /// <summary>
        /// Corridors along cubic bezier curves in CS2 metres, each with its network's full width;
        /// reported as "Tree spots on <paramref name="what"/>".
        /// </summary>
        public static KeepClear Curves(string what, IEnumerable<(RoadPoint Start, RoadPoint Control1, RoadPoint Control2, RoadPoint End, double WidthMetres)> curves)
        {
            if (curves == null) throw new ArgumentNullException(nameof(curves));
            return KeepClear.Corridors(what, curves.Select(c => ((IReadOnlyList<Cs2HorizontalCoordinate>)Polyline(c.Start, c.Control1, c.Control2, c.End), c.WidthMetres / 2d + ClearanceMetres)));
        }

        private static Cs2HorizontalCoordinate[] Polyline(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d)
        {
            double hull = Distance(a, b) + Distance(b, c) + Distance(c, d);
            int n = Math.Max(1, (int)Math.Ceiling(hull / StepMetres));
            var points = new Cs2HorizontalCoordinate[n + 1];
            for (int i = 0; i <= n; i++)
            {
                double t = i / (double)n, u = 1 - t;
                double w0 = u * u * u, w1 = 3 * u * u * t, w2 = 3 * u * t * t, w3 = t * t * t;
                points[i] = new Cs2HorizontalCoordinate(w0 * a.X + w1 * b.X + w2 * c.X + w3 * d.X, w0 * a.Z + w1 * b.Z + w2 * c.Z + w3 * d.Z);
            }
            return points;
        }

        private static double Distance(RoadPoint p, RoadPoint q) => Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Z - q.Z) * (p.Z - q.Z));
    }
}
