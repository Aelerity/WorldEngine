using System;

namespace WorldEngine.Core.Geodesy
{
    /// <summary>
    /// WGS84 ellipsoidal direct/inverse geodesic solver using Vincenty's
    /// iterative formulae. Checkpoint 10A constrains AOIs to short regional
    /// distances where convergence is well-conditioned, and validates this
    /// implementation against fixed GeographicLib 2.1 WGS84 reference values.
    /// </summary>
    internal static class Wgs84Geodesic
    {
        internal const double SemiMajorAxis = 6378137d;
        internal const double Flattening = 1d / 298.257223563d;
        internal const double SemiMinorAxis = (1d - Flattening) * SemiMajorAxis;
        private const int MaximumIterations = 200;
        private const double ConvergenceTolerance = 1e-13d;

        internal readonly struct InverseResult
        {
            public double DistanceMeters { get; }
            public double InitialAzimuthDegrees { get; }

            public InverseResult(double distanceMeters, double initialAzimuthDegrees)
            {
                DistanceMeters = distanceMeters;
                InitialAzimuthDegrees = initialAzimuthDegrees;
            }
        }

        internal static InverseResult Inverse(Wgs84Coordinate start, Wgs84Coordinate end)
        {
            double latitudeDelta = Math.Abs(start.LatitudeDegrees - end.LatitudeDegrees);
            double longitudeDelta = Math.Abs(Wgs84Coordinate.NormalizeLongitude(end.LongitudeDegrees - start.LongitudeDegrees));
            if (latitudeDelta <= 1e-15d && longitudeDelta <= 1e-15d)
                return new InverseResult(0d, 0d);

            double phi1 = DegreesToRadians(start.LatitudeDegrees);
            double phi2 = DegreesToRadians(end.LatitudeDegrees);
            double longitudeDifference = DegreesToRadians(Wgs84Coordinate.NormalizeLongitude(end.LongitudeDegrees - start.LongitudeDegrees));

            double u1 = Math.Atan((1d - Flattening) * Math.Tan(phi1));
            double u2 = Math.Atan((1d - Flattening) * Math.Tan(phi2));
            double sinU1 = Math.Sin(u1);
            double cosU1 = Math.Cos(u1);
            double sinU2 = Math.Sin(u2);
            double cosU2 = Math.Cos(u2);

            double lambda = longitudeDifference;
            double sinSigma = 0d;
            double cosSigma = 0d;
            double sigma = 0d;
            double sinAlpha = 0d;
            double cosSquaredAlpha = 0d;
            double cos2SigmaM = 0d;
            bool converged = false;

            for (int iteration = 0; iteration < MaximumIterations; iteration++)
            {
                double sinLambda = Math.Sin(lambda);
                double cosLambda = Math.Cos(lambda);
                double first = cosU2 * sinLambda;
                double second = cosU1 * sinU2 - sinU1 * cosU2 * cosLambda;
                sinSigma = Math.Sqrt(first * first + second * second);
                if (sinSigma == 0d)
                    return new InverseResult(0d, 0d);

                cosSigma = sinU1 * sinU2 + cosU1 * cosU2 * cosLambda;
                sigma = Math.Atan2(sinSigma, cosSigma);
                sinAlpha = cosU1 * cosU2 * sinLambda / sinSigma;
                cosSquaredAlpha = 1d - sinAlpha * sinAlpha;
                cos2SigmaM = cosSquaredAlpha <= 1e-24d
                    ? 0d
                    : cosSigma - 2d * sinU1 * sinU2 / cosSquaredAlpha;

                double c = Flattening / 16d * cosSquaredAlpha * (4d + Flattening * (4d - 3d * cosSquaredAlpha));
                double previousLambda = lambda;
                lambda = longitudeDifference + (1d - c) * Flattening * sinAlpha
                    * (sigma + c * sinSigma
                        * (cos2SigmaM + c * cosSigma * (-1d + 2d * cos2SigmaM * cos2SigmaM)));

                if (Math.Abs(lambda - previousLambda) <= ConvergenceTolerance)
                {
                    converged = true;
                    break;
                }
            }

            if (!converged)
                throw new InvalidOperationException("WGS84 inverse geodesic did not converge for the requested coordinates.");

            double uSquared = cosSquaredAlpha
                * (SemiMajorAxis * SemiMajorAxis - SemiMinorAxis * SemiMinorAxis)
                / (SemiMinorAxis * SemiMinorAxis);
            double coefficientA = 1d + uSquared / 16384d
                * (4096d + uSquared * (-768d + uSquared * (320d - 175d * uSquared)));
            double coefficientB = uSquared / 1024d
                * (256d + uSquared * (-128d + uSquared * (74d - 47d * uSquared)));
            double deltaSigma = coefficientB * sinSigma
                * (cos2SigmaM + coefficientB / 4d
                    * (cosSigma * (-1d + 2d * cos2SigmaM * cos2SigmaM)
                        - coefficientB / 6d * cos2SigmaM
                        * (-3d + 4d * sinSigma * sinSigma)
                        * (-3d + 4d * cos2SigmaM * cos2SigmaM)));
            double distance = SemiMinorAxis * coefficientA * (sigma - deltaSigma);
            double initialAzimuth = Math.Atan2(
                cosU2 * Math.Sin(lambda),
                cosU1 * sinU2 - sinU1 * cosU2 * Math.Cos(lambda));

            return new InverseResult(distance, NormalizeAzimuth(RadiansToDegrees(initialAzimuth)));
        }

        internal static Wgs84Coordinate Direct(Wgs84Coordinate start, double initialAzimuthDegrees, double distanceMeters)
        {
            if (double.IsNaN(distanceMeters) || double.IsInfinity(distanceMeters) || distanceMeters < 0d)
                throw new ArgumentOutOfRangeException(nameof(distanceMeters), "Distance must be finite and non-negative.");
            if (double.IsNaN(initialAzimuthDegrees) || double.IsInfinity(initialAzimuthDegrees))
                throw new ArgumentOutOfRangeException(nameof(initialAzimuthDegrees), "Azimuth must be finite.");
            if (distanceMeters == 0d)
                return start;

            double alpha1 = DegreesToRadians(NormalizeAzimuth(initialAzimuthDegrees));
            double phi1 = DegreesToRadians(start.LatitudeDegrees);
            double u1 = Math.Atan((1d - Flattening) * Math.Tan(phi1));
            double sinU1 = Math.Sin(u1);
            double cosU1 = Math.Cos(u1);
            double sinAlpha1 = Math.Sin(alpha1);
            double cosAlpha1 = Math.Cos(alpha1);
            double sigma1 = Math.Atan2(Math.Tan(u1), cosAlpha1);
            double sinAlpha = cosU1 * sinAlpha1;
            double cosSquaredAlpha = 1d - sinAlpha * sinAlpha;
            double uSquared = cosSquaredAlpha
                * (SemiMajorAxis * SemiMajorAxis - SemiMinorAxis * SemiMinorAxis)
                / (SemiMinorAxis * SemiMinorAxis);
            double coefficientA = 1d + uSquared / 16384d
                * (4096d + uSquared * (-768d + uSquared * (320d - 175d * uSquared)));
            double coefficientB = uSquared / 1024d
                * (256d + uSquared * (-128d + uSquared * (74d - 47d * uSquared)));

            double sigma = distanceMeters / (SemiMinorAxis * coefficientA);
            bool converged = false;
            double sinSigma = 0d;
            double cosSigma = 0d;
            double cos2SigmaM = 0d;

            for (int iteration = 0; iteration < MaximumIterations; iteration++)
            {
                cos2SigmaM = Math.Cos(2d * sigma1 + sigma);
                sinSigma = Math.Sin(sigma);
                cosSigma = Math.Cos(sigma);
                double deltaSigma = coefficientB * sinSigma
                    * (cos2SigmaM + coefficientB / 4d
                        * (cosSigma * (-1d + 2d * cos2SigmaM * cos2SigmaM)
                            - coefficientB / 6d * cos2SigmaM
                            * (-3d + 4d * sinSigma * sinSigma)
                            * (-3d + 4d * cos2SigmaM * cos2SigmaM)));
                double nextSigma = distanceMeters / (SemiMinorAxis * coefficientA) + deltaSigma;
                if (Math.Abs(nextSigma - sigma) <= ConvergenceTolerance)
                {
                    sigma = nextSigma;
                    converged = true;
                    break;
                }
                sigma = nextSigma;
            }

            if (!converged)
                throw new InvalidOperationException("WGS84 direct geodesic did not converge for the requested coordinate and distance.");

            cos2SigmaM = Math.Cos(2d * sigma1 + sigma);
            sinSigma = Math.Sin(sigma);
            cosSigma = Math.Cos(sigma);
            double temporary = sinU1 * sinSigma - cosU1 * cosSigma * cosAlpha1;
            double phi2 = Math.Atan2(
                sinU1 * cosSigma + cosU1 * sinSigma * cosAlpha1,
                (1d - Flattening) * Math.Sqrt(sinAlpha * sinAlpha + temporary * temporary));
            double lambda = Math.Atan2(
                sinSigma * sinAlpha1,
                cosU1 * cosSigma - sinU1 * sinSigma * cosAlpha1);
            double c = Flattening / 16d * cosSquaredAlpha * (4d + Flattening * (4d - 3d * cosSquaredAlpha));
            double longitudeCorrection = lambda - (1d - c) * Flattening * sinAlpha
                * (sigma + c * sinSigma
                    * (cos2SigmaM + c * cosSigma * (-1d + 2d * cos2SigmaM * cos2SigmaM)));
            double longitude2 = start.LongitudeDegrees + RadiansToDegrees(longitudeCorrection);

            return new Wgs84Coordinate(RadiansToDegrees(phi2), longitude2);
        }

        private static double NormalizeAzimuth(double degrees)
        {
            double normalized = degrees % 360d;
            if (normalized < -180d) normalized += 360d;
            if (normalized >= 180d) normalized -= 360d;
            return normalized == 0d ? 0d : normalized;
        }

        private static double DegreesToRadians(double degrees) => degrees * (Math.PI / 180d);
        private static double RadiansToDegrees(double radians) => radians * (180d / Math.PI);
    }
}
