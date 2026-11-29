using System;
using System.Globalization;

namespace WorldEngine.Core.Geometry
{
    /// <summary>
    /// Canonical local AEQD coordinate in metres: X=east, Z=north.
    /// </summary>
    public readonly struct LocalCoordinate : IEquatable<LocalCoordinate>
    {
        public double X { get; }
        public double Z { get; }

        public LocalCoordinate(double x, double z)
        {
            if (!IsFinite(x)) throw new ArgumentOutOfRangeException(nameof(x), "X must be finite.");
            if (!IsFinite(z)) throw new ArgumentOutOfRangeException(nameof(z), "Z must be finite.");
            X = x == 0d ? 0d : x;
            Z = z == 0d ? 0d : z;
        }

        public double DistanceFromOrigin => Math.Sqrt(X * X + Z * Z);

        public bool Equals(LocalCoordinate other) => X.Equals(other.X) && Z.Equals(other.Z);
        public override bool Equals(object? obj) => obj is LocalCoordinate other && Equals(other);
        public override int GetHashCode()
        {
            unchecked { return (X.GetHashCode() * 397) ^ Z.GetHashCode(); }
        }
        public override string ToString() => X.ToString("R", CultureInfo.InvariantCulture) + "," + Z.ToString("R", CultureInfo.InvariantCulture);
        public static bool operator ==(LocalCoordinate left, LocalCoordinate right) => left.Equals(right);
        public static bool operator !=(LocalCoordinate left, LocalCoordinate right) => !left.Equals(right);

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }

    /// <summary>
    /// Game-horizontal coordinate in CS2 metres after map rotation and explicit scale.
    /// This remains game-independent and contains no Unity or Game types.
    /// </summary>
    public readonly struct Cs2HorizontalCoordinate : IEquatable<Cs2HorizontalCoordinate>
    {
        public double X { get; }
        public double Z { get; }

        public Cs2HorizontalCoordinate(double x, double z)
        {
            if (!IsFinite(x)) throw new ArgumentOutOfRangeException(nameof(x), "X must be finite.");
            if (!IsFinite(z)) throw new ArgumentOutOfRangeException(nameof(z), "Z must be finite.");
            X = x == 0d ? 0d : x;
            Z = z == 0d ? 0d : z;
        }

        public bool Equals(Cs2HorizontalCoordinate other) => X.Equals(other.X) && Z.Equals(other.Z);
        public override bool Equals(object? obj) => obj is Cs2HorizontalCoordinate other && Equals(other);
        public override int GetHashCode()
        {
            unchecked { return (X.GetHashCode() * 397) ^ Z.GetHashCode(); }
        }
        public override string ToString() => X.ToString("R", CultureInfo.InvariantCulture) + "," + Z.ToString("R", CultureInfo.InvariantCulture);
        public static bool operator ==(Cs2HorizontalCoordinate left, Cs2HorizontalCoordinate right) => left.Equals(right);
        public static bool operator !=(Cs2HorizontalCoordinate left, Cs2HorizontalCoordinate right) => !left.Equals(right);

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
