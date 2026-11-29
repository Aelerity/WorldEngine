using System;
using System.Collections.Generic;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Projection;

namespace WorldEngine.Core.Geometry
{
    /// <summary>
    /// Immutable real-world map footprint derived from the canonical coordinate
    /// context. The local boundary is expressed in true east/north AEQD metres.
    /// </summary>
    public sealed class AreaOfInterest
    {
        private const int EnvelopeSamplesPerEdge = 256;
        private readonly LocalCoordinate[] _localBoundary;
        private readonly Wgs84Coordinate[] _wgs84Boundary;
        private readonly IReadOnlyList<LocalCoordinate> _localBoundaryView;
        private readonly IReadOnlyList<Wgs84Coordinate> _wgs84BoundaryView;

        public Wgs84Coordinate CenterWgs84 { get; }
        public double RealWorldWidthMeters { get; }
        public double RealWorldHeightMeters { get; }
        public double RotationDegrees { get; }
        public IReadOnlyList<LocalCoordinate> LocalBoundary => _localBoundaryView;
        public IReadOnlyList<Wgs84Coordinate> Wgs84Boundary => _wgs84BoundaryView;
        public GeographicEnvelope ProviderQueryEnvelope { get; }
        public bool CrossesAntimeridian => ProviderQueryEnvelope.CrossesAntimeridian;

        internal AreaOfInterest(
            Wgs84Coordinate center,
            MapGeometryProfile profile,
            double rotationDegrees,
            EllipsoidalAeqdProjection projection)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (projection == null) throw new ArgumentNullException(nameof(projection));

            CenterWgs84 = center;
            RealWorldWidthMeters = profile.RealWorldWidthMeters;
            RealWorldHeightMeters = profile.RealWorldHeightMeters;
            RotationDegrees = rotationDegrees;

            double halfWidth = profile.RealWorldWidthMeters * 0.5d;
            double halfHeight = profile.RealWorldHeightMeters * 0.5d;
            LocalCoordinate[] mapAligned =
            {
                new LocalCoordinate(-halfWidth, -halfHeight),
                new LocalCoordinate(halfWidth, -halfHeight),
                new LocalCoordinate(halfWidth, halfHeight),
                new LocalCoordinate(-halfWidth, halfHeight)
            };

            _localBoundary = new LocalCoordinate[4];
            _wgs84Boundary = new Wgs84Coordinate[4];
            for (int i = 0; i < mapAligned.Length; i++)
            {
                _localBoundary[i] = MapCoordinateContext.RotateClockwise(mapAligned[i], -rotationDegrees);
                _wgs84Boundary[i] = projection.Inverse(_localBoundary[i]);
            }
            _localBoundaryView = Array.AsReadOnly(_localBoundary);
            _wgs84BoundaryView = Array.AsReadOnly(_wgs84Boundary);

            List<Wgs84Coordinate> envelopeSamples = new List<Wgs84Coordinate>(4 * (EnvelopeSamplesPerEdge + 1));
            for (int edge = 0; edge < _localBoundary.Length; edge++)
            {
                LocalCoordinate start = _localBoundary[edge];
                LocalCoordinate end = _localBoundary[(edge + 1) % _localBoundary.Length];
                for (int sampleIndex = 0; sampleIndex <= EnvelopeSamplesPerEdge; sampleIndex++)
                {
                    double fraction = sampleIndex / (double)EnvelopeSamplesPerEdge;
                    LocalCoordinate sample = new LocalCoordinate(
                        start.X + (end.X - start.X) * fraction,
                        start.Z + (end.Z - start.Z) * fraction);
                    envelopeSamples.Add(projection.Inverse(sample));
                }
            }
            ProviderQueryEnvelope = GeographicEnvelope.FromSamples(center, envelopeSamples);
        }
    }
}
