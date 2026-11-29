using System;
using System.Globalization;

namespace WorldEngine.Core.Geodesy
{
    /// <summary>
    /// Immutable WGS84 geographic coordinate. Latitude is degrees north and
    /// longitude is degrees east normalized to [-180, 180).
    /// </summary>
    public readonly struct Wgs84Coordinate : IEquatable<Wgs84Coordinate>
    {
        public double LatitudeDegrees { get; }
        public double LongitudeDegrees { get; }

        public Wgs84Coordinate(double latitudeDegrees, double longitudeDegrees)
        {
            if (!IsFinite(latitudeDegrees))
                throw new ArgumentOutOfRangeException(nameof(latitudeDegrees), "Latitude must be finite.");
            if (!IsFinite(longitudeDegrees))
                throw new ArgumentOutOfRangeException(nameof(longitudeDegrees), "Longitude must be finite.");
            if (latitudeDegrees < -90d || latitudeDegrees > 90d)
                throw new ArgumentOutOfRangeException(nameof(latitudeDegrees), "Latitude must be in [-90, 90] degrees.");

            LatitudeDegrees = CanonicalZero(latitudeDegrees);
            LongitudeDegrees = CanonicalZero(NormalizeLongitude(longitudeDegrees));
        }

        public static double NormalizeLongitude(double longitudeDegrees)
        {
            if (!IsFinite(longitudeDegrees))
                throw new ArgumentOutOfRangeException(nameof(longitudeDegrees), "Longitude must be finite.");

            double normalized = longitudeDegrees % 360d;
            if (normalized < -180d)
                normalized += 360d;
            else if (normalized >= 180d)
                normalized -= 360d;
            return CanonicalZero(normalized);
        }

        public bool Equals(Wgs84Coordinate other)
        {
            return LatitudeDegrees.Equals(other.LatitudeDegrees)
                && LongitudeDegrees.Equals(other.LongitudeDegrees);
        }

        public override bool Equals(object? obj)
        {
            return obj is Wgs84Coordinate other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + LatitudeDegrees.GetHashCode();
                hash = hash * 31 + LongitudeDegrees.GetHashCode();
                return hash;
            }
        }

        public override string ToString()
        {
            return LatitudeDegrees.ToString("R", CultureInfo.InvariantCulture)
                + ","
                + LongitudeDegrees.ToString("R", CultureInfo.InvariantCulture);
        }

        public static bool operator ==(Wgs84Coordinate left, Wgs84Coordinate right) => left.Equals(right);
        public static bool operator !=(Wgs84Coordinate left, Wgs84Coordinate right) => !left.Equals(right);

        internal static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        internal static double CanonicalZero(double value)
        {
            return value == 0d ? 0d : value;
        }
    }
}
