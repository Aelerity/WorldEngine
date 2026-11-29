using System;
using System.Collections.Generic;
using System.Globalization;

namespace WorldEngine.Core.Geodesy
{
    public readonly struct LongitudeInterval : IEquatable<LongitudeInterval>
    {
        public double WestDegrees { get; }
        public double EastDegrees { get; }

        public LongitudeInterval(double westDegrees, double eastDegrees)
        {
            if (!Wgs84Coordinate.IsFinite(westDegrees) || !Wgs84Coordinate.IsFinite(eastDegrees))
                throw new ArgumentOutOfRangeException(nameof(westDegrees), "Longitude interval endpoints must be finite.");
            if (westDegrees < -180d || westDegrees > 180d || eastDegrees < -180d || eastDegrees > 180d || westDegrees > eastDegrees)
                throw new ArgumentOutOfRangeException(nameof(westDegrees), "Longitude interval must satisfy -180 <= west <= east <= 180.");
            WestDegrees = westDegrees == 0d ? 0d : westDegrees;
            EastDegrees = eastDegrees == 0d ? 0d : eastDegrees;
        }

        public bool Contains(double longitudeDegrees, double toleranceDegrees = 0d)
        {
            if (toleranceDegrees < 0d) throw new ArgumentOutOfRangeException(nameof(toleranceDegrees));
            double normalized = Wgs84Coordinate.NormalizeLongitude(longitudeDegrees);
            if (normalized == -180d && EastDegrees == 180d)
                return true;
            return normalized >= WestDegrees - toleranceDegrees && normalized <= EastDegrees + toleranceDegrees;
        }

        public bool Equals(LongitudeInterval other) => WestDegrees.Equals(other.WestDegrees) && EastDegrees.Equals(other.EastDegrees);
        public override bool Equals(object? obj) => obj is LongitudeInterval other && Equals(other);
        public override int GetHashCode()
        {
            unchecked { return (WestDegrees.GetHashCode() * 397) ^ EastDegrees.GetHashCode(); }
        }
        public override string ToString() => "[" + WestDegrees.ToString("R", CultureInfo.InvariantCulture) + "," + EastDegrees.ToString("R", CultureInfo.InvariantCulture) + "]";
    }

    /// <summary>
    /// Conservative provider query envelope. Antimeridian-crossing AOIs use two
    /// ordinary longitude intervals instead of one near-global rectangle.
    /// </summary>
    public sealed class GeographicEnvelope
    {
        private readonly LongitudeInterval[] _longitudeIntervals;
        private readonly IReadOnlyList<LongitudeInterval> _longitudeIntervalView;

        public double SouthDegrees { get; }
        public double NorthDegrees { get; }
        public IReadOnlyList<LongitudeInterval> LongitudeIntervals => _longitudeIntervalView;
        public bool CrossesAntimeridian => _longitudeIntervals.Length == 2;

        private GeographicEnvelope(double southDegrees, double northDegrees, LongitudeInterval[] longitudeIntervals)
        {
            SouthDegrees = southDegrees;
            NorthDegrees = northDegrees;
            _longitudeIntervals = longitudeIntervals;
            _longitudeIntervalView = Array.AsReadOnly(_longitudeIntervals);
        }

        public static GeographicEnvelope FromSamples(Wgs84Coordinate center, IReadOnlyList<Wgs84Coordinate> samples, double paddingDegrees = 1e-5d)
        {
            if (samples == null || samples.Count == 0)
                throw new ArgumentException("At least one geographic sample is required.", nameof(samples));
            if (!Wgs84Coordinate.IsFinite(paddingDegrees) || paddingDegrees < 0d || paddingDegrees > 1d)
                throw new ArgumentOutOfRangeException(nameof(paddingDegrees));

            double south = 90d;
            double north = -90d;
            double minimumUnwrapped = double.PositiveInfinity;
            double maximumUnwrapped = double.NegativeInfinity;

            for (int i = 0; i < samples.Count; i++)
            {
                Wgs84Coordinate sample = samples[i];
                south = Math.Min(south, sample.LatitudeDegrees);
                north = Math.Max(north, sample.LatitudeDegrees);
                double unwrapped = UnwrapNear(sample.LongitudeDegrees, center.LongitudeDegrees);
                minimumUnwrapped = Math.Min(minimumUnwrapped, unwrapped);
                maximumUnwrapped = Math.Max(maximumUnwrapped, unwrapped);
            }

            south = Math.Max(-90d, south - paddingDegrees);
            north = Math.Min(90d, north + paddingDegrees);
            minimumUnwrapped -= paddingDegrees;
            maximumUnwrapped += paddingDegrees;

            double span = maximumUnwrapped - minimumUnwrapped;
            if (span >= 180d)
                throw new NotSupportedException(
                    "Checkpoint 10A does not support AOIs whose conservative provider envelope spans 180 degrees or more of longitude. "
                    + "This fail-closed guard prevents pole-crossing/near-global provider requests.");

            List<LongitudeInterval> intervals = new List<LongitudeInterval>(2);
            if (minimumUnwrapped >= -180d && maximumUnwrapped <= 180d)
            {
                intervals.Add(new LongitudeInterval(minimumUnwrapped, maximumUnwrapped));
            }
            else if (maximumUnwrapped > 180d)
            {
                if (minimumUnwrapped < -180d)
                    throw new InvalidOperationException("Geographic provider envelope crosses both antimeridian representations.");
                intervals.Add(new LongitudeInterval(-180d, maximumUnwrapped - 360d));
                intervals.Add(new LongitudeInterval(minimumUnwrapped, 180d));
            }
            else
            {
                if (minimumUnwrapped >= -180d)
                    throw new InvalidOperationException("Invalid antimeridian envelope state.");
                intervals.Add(new LongitudeInterval(-180d, maximumUnwrapped));
                intervals.Add(new LongitudeInterval(minimumUnwrapped + 360d, 180d));
            }

            intervals.Sort((left, right) => left.WestDegrees.CompareTo(right.WestDegrees));
            return new GeographicEnvelope(south, north, intervals.ToArray());
        }

        public bool Contains(Wgs84Coordinate coordinate, double toleranceDegrees = 1e-9d)
        {
            if (coordinate.LatitudeDegrees < SouthDegrees - toleranceDegrees || coordinate.LatitudeDegrees > NorthDegrees + toleranceDegrees)
                return false;
            for (int i = 0; i < _longitudeIntervals.Length; i++)
            {
                if (_longitudeIntervals[i].Contains(coordinate.LongitudeDegrees, toleranceDegrees))
                    return true;
            }
            return false;
        }

        private static double UnwrapNear(double longitudeDegrees, double referenceLongitudeDegrees)
        {
            double normalized = Wgs84Coordinate.NormalizeLongitude(longitudeDegrees);
            double reference = Wgs84Coordinate.NormalizeLongitude(referenceLongitudeDegrees);
            double delta = normalized - reference;
            if (delta > 180d) normalized -= 360d;
            else if (delta < -180d) normalized += 360d;
            return normalized;
        }
    }
}
