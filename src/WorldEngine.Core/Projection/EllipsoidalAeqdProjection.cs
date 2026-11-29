using System;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Projection
{
    /// <summary>
    /// Local ellipsoidal azimuthal-equidistant projection centered on one WGS84
    /// coordinate. X is east and Z is north. Radial distance and azimuth are
    /// obtained from the WGS84 ellipsoidal geodesic rather than a sphere or
    /// degree-linear approximation.
    /// </summary>
    public sealed class EllipsoidalAeqdProjection
    {
        public const string AlgorithmId = "WGS84_ELLIPSOIDAL_AEQD_VINCENTY_VALIDATED_GEOGRAPHICLIB_2_1";

        public Wgs84Coordinate Center { get; }

        public EllipsoidalAeqdProjection(Wgs84Coordinate center)
        {
            Center = center;
        }

        public LocalCoordinate Forward(Wgs84Coordinate coordinate)
        {
            Wgs84Geodesic.InverseResult inverse = Wgs84Geodesic.Inverse(Center, coordinate);
            double azimuthRadians = inverse.InitialAzimuthDegrees * (Math.PI / 180d);
            double x = inverse.DistanceMeters * Math.Sin(azimuthRadians);
            double z = inverse.DistanceMeters * Math.Cos(azimuthRadians);
            return new LocalCoordinate(x, z);
        }

        public Wgs84Coordinate Inverse(LocalCoordinate local)
        {
            double distance = local.DistanceFromOrigin;
            if (distance == 0d)
                return Center;
            double azimuthDegrees = Math.Atan2(local.X, local.Z) * (180d / Math.PI);
            return Wgs84Geodesic.Direct(Center, azimuthDegrees, distance);
        }

        public string Definition =>
            "+proj=aeqd +lat_0=" + Center.LatitudeDegrees.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
            + " +lon_0=" + Center.LongitudeDegrees.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
            + " +datum=WGS84 +units=m +x_axis=east +z_axis=north";
    }
}
