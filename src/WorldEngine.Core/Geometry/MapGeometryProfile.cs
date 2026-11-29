using System;

namespace WorldEngine.Core.Geometry
{
    /// <summary>
    /// Explicit relationship between real-world metres and CS2 horizontal metres.
    /// Anisotropic stretching is intentionally rejected.
    /// </summary>
    public sealed class MapGeometryProfile
    {
        public const double Phase1MaximumDimensionMeters = 250000d;

        public double RealWorldWidthMeters { get; }
        public double RealWorldHeightMeters { get; }
        public double Cs2WidthMeters { get; }
        public double Cs2HeightMeters { get; }
        public double HorizontalScale { get; }

        public MapGeometryProfile(
            double realWorldWidthMeters,
            double realWorldHeightMeters,
            double cs2WidthMeters,
            double cs2HeightMeters)
        {
            ValidateDimension(realWorldWidthMeters, nameof(realWorldWidthMeters));
            ValidateDimension(realWorldHeightMeters, nameof(realWorldHeightMeters));
            ValidateDimension(cs2WidthMeters, nameof(cs2WidthMeters));
            ValidateDimension(cs2HeightMeters, nameof(cs2HeightMeters));

            double scaleX = cs2WidthMeters / realWorldWidthMeters;
            double scaleZ = cs2HeightMeters / realWorldHeightMeters;
            if (!IsFinite(scaleX) || scaleX <= 0d || !IsFinite(scaleZ) || scaleZ <= 0d)
                throw new ArgumentOutOfRangeException(nameof(cs2WidthMeters), "Horizontal scale must be finite and positive.");
            double scaleTolerance = Math.Max(1d, Math.Max(Math.Abs(scaleX), Math.Abs(scaleZ))) * 1e-12d;
            if (Math.Abs(scaleX - scaleZ) > scaleTolerance)
                throw new ArgumentException("Anisotropic horizontal stretching is not supported. CS2 X/Z scale must be uniform.");

            RealWorldWidthMeters = realWorldWidthMeters;
            RealWorldHeightMeters = realWorldHeightMeters;
            Cs2WidthMeters = cs2WidthMeters;
            Cs2HeightMeters = cs2HeightMeters;
            HorizontalScale = scaleX;
        }

        public static MapGeometryProfile UnscaledSquare(double widthMeters)
        {
            return new MapGeometryProfile(widthMeters, widthMeters, widthMeters, widthMeters);
        }

        public static MapGeometryProfile ScaledSquare(double realWorldWidthMeters, double horizontalScale)
        {
            if (!IsFinite(horizontalScale) || horizontalScale <= 0d)
                throw new ArgumentOutOfRangeException(nameof(horizontalScale), "Horizontal scale must be finite and positive.");
            return new MapGeometryProfile(
                realWorldWidthMeters,
                realWorldWidthMeters,
                realWorldWidthMeters * horizontalScale,
                realWorldWidthMeters * horizontalScale);
        }

        private static void ValidateDimension(double value, string parameterName)
        {
            if (!IsFinite(value) || value <= 0d)
                throw new ArgumentOutOfRangeException(parameterName, "Map dimensions must be finite and positive.");
            if (value > Phase1MaximumDimensionMeters)
                throw new ArgumentOutOfRangeException(parameterName,
                    "Checkpoint 10A supports dimensions up to " + Phase1MaximumDimensionMeters + " metres. This is a numerical-validation guard, not a final product limit.");
        }

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
