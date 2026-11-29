using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Projection;

namespace WorldEngine.Core.Geometry
{
    /// <summary>
    /// Single immutable coordinate authority for all real-world layers.
    /// Pipeline: WGS84 ↔ ellipsoidal AEQD local X=east/Z=north ↔ clockwise map
    /// rotation ↔ explicit uniform real-to-CS2 scale.
    /// </summary>
    public sealed class MapCoordinateContext
    {
        private readonly EllipsoidalAeqdProjection _projection;

        public Wgs84Coordinate CenterWgs84 { get; }
        public MapGeometryProfile GeometryProfile { get; }
        public double RealWorldWidthMeters => GeometryProfile.RealWorldWidthMeters;
        public double RealWorldHeightMeters => GeometryProfile.RealWorldHeightMeters;
        public double RotationDegrees { get; }
        public double HorizontalScale => GeometryProfile.HorizontalScale;
        public string ProjectionDefinition => _projection.Definition;
        public string ProjectionAlgorithmId => EllipsoidalAeqdProjection.AlgorithmId;
        public AreaOfInterest AreaOfInterest { get; }
        public IReadOnlyList<LocalCoordinate> MapBoundaryLocal => AreaOfInterest.LocalBoundary;
        public IReadOnlyList<Wgs84Coordinate> MapBoundaryWgs84 => AreaOfInterest.Wgs84Boundary;
        public GeographicEnvelope ProviderQueryEnvelope => AreaOfInterest.ProviderQueryEnvelope;

        public MapCoordinateContext(Wgs84Coordinate center, MapGeometryProfile geometryProfile, double rotationDegrees = 0d)
        {
            if (geometryProfile == null) throw new ArgumentNullException(nameof(geometryProfile));
            if (!Wgs84Coordinate.IsFinite(rotationDegrees))
                throw new ArgumentOutOfRangeException(nameof(rotationDegrees), "Rotation must be finite.");

            CenterWgs84 = center;
            GeometryProfile = geometryProfile;
            RotationDegrees = NormalizeRotation(rotationDegrees);
            _projection = new EllipsoidalAeqdProjection(center);
            AreaOfInterest = new AreaOfInterest(center, geometryProfile, RotationDegrees, _projection);
        }

        public static MapCoordinateContext CreateSquare(Wgs84Coordinate center, double realWorldWidthMeters, double rotationDegrees = 0d, double horizontalScale = 1d)
        {
            return new MapCoordinateContext(center, MapGeometryProfile.ScaledSquare(realWorldWidthMeters, horizontalScale), rotationDegrees);
        }

        public LocalCoordinate RealToLocal(Wgs84Coordinate coordinate) => _projection.Forward(coordinate);
        public Wgs84Coordinate LocalToReal(LocalCoordinate coordinate) => _projection.Inverse(coordinate);

        public Cs2HorizontalCoordinate LocalToCS2(LocalCoordinate local)
        {
            LocalCoordinate rotated = RotateClockwise(local, RotationDegrees);
            return new Cs2HorizontalCoordinate(rotated.X * HorizontalScale, rotated.Z * HorizontalScale);
        }

        public LocalCoordinate CS2ToLocal(Cs2HorizontalCoordinate coordinate)
        {
            LocalCoordinate unscaled = new LocalCoordinate(coordinate.X / HorizontalScale, coordinate.Z / HorizontalScale);
            return RotateClockwise(unscaled, -RotationDegrees);
        }

        public Cs2HorizontalCoordinate RealToCS2(Wgs84Coordinate coordinate) => LocalToCS2(RealToLocal(coordinate));
        public Wgs84Coordinate CS2ToReal(Cs2HorizontalCoordinate coordinate) => LocalToReal(CS2ToLocal(coordinate));

        public string ToCanonicalMetadata()
        {
            StringBuilder builder = new StringBuilder(768);
            Append(builder, "schema", "worldengine-map-coordinate-context-v1");
            Append(builder, "projectionAlgorithm", ProjectionAlgorithmId);
            Append(builder, "projectionDefinition", ProjectionDefinition);
            Append(builder, "centerLatitudeDegrees", Format(CenterWgs84.LatitudeDegrees));
            Append(builder, "centerLongitudeDegrees", Format(CenterWgs84.LongitudeDegrees));
            Append(builder, "realWorldWidthMeters", Format(GeometryProfile.RealWorldWidthMeters));
            Append(builder, "realWorldHeightMeters", Format(GeometryProfile.RealWorldHeightMeters));
            Append(builder, "cs2WidthMeters", Format(GeometryProfile.Cs2WidthMeters));
            Append(builder, "cs2HeightMeters", Format(GeometryProfile.Cs2HeightMeters));
            Append(builder, "horizontalScale", Format(HorizontalScale));
            Append(builder, "rotationDegreesClockwise", Format(RotationDegrees));
            Append(builder, "crossesAntimeridian", AreaOfInterest.CrossesAntimeridian ? "true" : "false");
            Append(builder, "providerSouthDegrees", Format(ProviderQueryEnvelope.SouthDegrees));
            Append(builder, "providerNorthDegrees", Format(ProviderQueryEnvelope.NorthDegrees));
            for (int i = 0; i < ProviderQueryEnvelope.LongitudeIntervals.Count; i++)
            {
                LongitudeInterval interval = ProviderQueryEnvelope.LongitudeIntervals[i];
                Append(builder, "providerLongitudeInterval" + i + "WestDegrees", Format(interval.WestDegrees));
                Append(builder, "providerLongitudeInterval" + i + "EastDegrees", Format(interval.EastDegrees));
            }
            for (int i = 0; i < MapBoundaryWgs84.Count; i++)
            {
                Append(builder, "boundary" + i + "LatitudeDegrees", Format(MapBoundaryWgs84[i].LatitudeDegrees));
                Append(builder, "boundary" + i + "LongitudeDegrees", Format(MapBoundaryWgs84[i].LongitudeDegrees));
            }
            return builder.ToString();
        }

        internal static LocalCoordinate RotateClockwise(LocalCoordinate coordinate, double degrees)
        {
            if (degrees == 0d) return coordinate;
            double radians = degrees * (Math.PI / 180d);
            double cosine = Math.Cos(radians);
            double sine = Math.Sin(radians);
            return new LocalCoordinate(
                coordinate.X * cosine + coordinate.Z * sine,
                -coordinate.X * sine + coordinate.Z * cosine);
        }

        private static double NormalizeRotation(double degrees)
        {
            double normalized = degrees % 360d;
            if (normalized < -180d) normalized += 360d;
            if (normalized >= 180d) normalized -= 360d;
            return normalized == 0d ? 0d : normalized;
        }

        private static void Append(StringBuilder builder, string key, string value)
        {
            builder.Append(key);
            builder.Append('=');
            builder.Append(value);
            builder.Append('\n');
        }

        private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    }
}
