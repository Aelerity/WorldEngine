using System;
using System.Globalization;
using WorldEngine.Core.Capabilities;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Projection;

namespace WorldEngine.Core.Tests
{
    /// <summary>Projection, coordinate context, map geometry profile and rail capability selection.</summary>
    internal static class CoordinateTests
    {
        private static int s_checkCount;

        public static int Run()
        {
            int failures = 0;
            RailPrefabCapabilityCandidate genericRail = RailCandidate();
            Check("source train prefab is accepted without final TrainTrack semantic", RailPrefabCapabilitySelector.Evaluate(genericRail).Accepted, ref failures);
            RailPrefabCapabilityCandidate combinedTrackFlags = RailCandidate(); combinedTrackFlags.TrackTypes = 3;
            Check("Train flag plus additional track bits is accepted", RailPrefabCapabilitySelector.Evaluate(combinedTrackFlags).Accepted, ref failures);
            RailPrefabCapabilityCandidate tramOnly = RailCandidate(); tramOnly.TrackTypes = 2;
            Check("non-Train TrackTypes is rejected", !RailPrefabCapabilitySelector.Evaluate(tramOnly).Accepted, ref failures);
            RailPrefabCapabilityCandidate bridgeRail = RailCandidate(); bridgeRail.RequireElevated = true; bridgeRail.EdgeLengthMinimum = 76.8;
            Check("RequireElevated bridge capability is not a generic surface candidate", !RailPrefabCapabilitySelector.Evaluate(bridgeRail).Accepted, ref failures);
            RailPrefabCapabilityCandidate stationRail = RailCandidate(); stationRail.HasStopRequirements = true;
            Check("stop-section capability is not a generic surface candidate", !RailPrefabCapabilitySelector.Evaluate(stationRail).Accepted, ref failures);
            RailPrefabCapabilityCandidate validElevation = RailCandidate(); validElevation.ElevationMinimum = -50; validElevation.ElevationMaximum = 50;
            Check("elevation range containing +16m is accepted", RailPrefabCapabilitySelector.Evaluate(validElevation).Accepted, ref failures);
            RailPrefabCapabilityCandidate invalidElevation = RailCandidate(); invalidElevation.ElevationMaximum = 12;
            Check("elevation range excluding +16m is rejected", !RailPrefabCapabilitySelector.Evaluate(invalidElevation).Accepted, ref failures);
            RailPrefabCapabilityCandidate bridgeAndGeneric = RailCandidate(); bridgeAndGeneric.StableId = "bridge"; bridgeAndGeneric.DeterministicOrder = 1; bridgeAndGeneric.RequireElevated = true;
            Check("generic capability ranks ahead of specialized bridge", ReferenceEquals(RailPrefabCapabilitySelector.SelectBest(new[] { bridgeAndGeneric, genericRail }), genericRail), ref failures);
            RailPrefabCapabilityCandidate stableB = RailCandidate(); stableB.StableId = "TrackPrefab:B"; stableB.DeterministicOrder = 1;
            RailPrefabCapabilityCandidate stableA = RailCandidate(); stableA.StableId = "TrackPrefab:A"; stableA.DeterministicOrder = 99;
            Check("equal capabilities use stable PrefabID ordering", ReferenceEquals(RailPrefabCapabilitySelector.SelectBest(new[] { stableB, stableA }), stableA), ref failures);

            double checkpoint10aMaximumReferenceErrorMeters = 0d;
            double checkpoint10aMaximumRoundTripErrorMeters = 0d;
            ProjectionReferenceCase[] projectionReferences =
            {
                new ProjectionReferenceCase("San Francisco", 37.7749, -122.4194, 45d, 100000d, 38.409173254450920, -121.609824151765267),
                new ProjectionReferenceCase("Sacramento", 38.5816, -121.4944, 123.456d, 57344d, 38.295525463163230, -120.947493635355585),
                new ProjectionReferenceCase("Zurich", 47.3769, 8.5417, 270d, 28672d, 47.376271282798811, 8.162039510665480),
                new ProjectionReferenceCase("antimeridian east", 0d, 179.95d, 90d, 114688d, 0d, -179.019740166949020),
                new ProjectionReferenceCase("antimeridian west", 10d, -179.95d, 270d, 114688d, 9.998356428545629, 179.003955846343189),
                new ProjectionReferenceCase("high latitude", 78.2232d, 15.6469d, 32d, 114688d, 79.080940235549761, 18.520846520523456),
                new ProjectionReferenceCase("equator", 0d, 0d, 180d, 57344d, -0.518601490709998d, 0d),
                new ProjectionReferenceCase("southern hemisphere", -33.8688d, 151.2093d, 315d, 114688d, -33.134558372082850d, 150.340213691186079d)
            };
            for (int i = 0; i < projectionReferences.Length; i++)
            {
                ProjectionReferenceCase reference = projectionReferences[i];
                Wgs84Coordinate center = new Wgs84Coordinate(reference.CenterLatitude, reference.CenterLongitude);
                Wgs84Coordinate endpoint = new Wgs84Coordinate(reference.EndpointLatitude, reference.EndpointLongitude);
                EllipsoidalAeqdProjection projection = new EllipsoidalAeqdProjection(center);
                LocalCoordinate projectedReference = projection.Forward(endpoint);
                double azimuthRadians = reference.AzimuthDegrees * Math.PI / 180d;
                LocalCoordinate expected = new LocalCoordinate(
                    reference.DistanceMeters * Math.Sin(azimuthRadians),
                    reference.DistanceMeters * Math.Cos(azimuthRadians));
                double referenceError = LocalDistance(projectedReference, expected);
                checkpoint10aMaximumReferenceErrorMeters = Math.Max(checkpoint10aMaximumReferenceErrorMeters, referenceError);
                Check("10A GeographicLib reference forward " + reference.Name + " < 1 mm", referenceError < 0.001d, ref failures);

                Wgs84Coordinate inverse = projection.Inverse(expected);
                Check("10A GeographicLib reference inverse latitude " + reference.Name,
                    Math.Abs(inverse.LatitudeDegrees - reference.EndpointLatitude) < 1e-9d, ref failures);
                Check("10A GeographicLib reference inverse longitude " + reference.Name,
                    Math.Abs(LongitudeDeltaDegrees(inverse.LongitudeDegrees, reference.EndpointLongitude)) < 1e-9d, ref failures);
            }

            CoordinateFixture[] coordinateFixtures =
            {
                new CoordinateFixture("San Francisco", 37.7749d, -122.4194d, 14336d, 0d, 1d, false),
                new CoordinateFixture("Sacramento", 38.5816d, -121.4944d, 28672d, 15d, 1.25d, false),
                new CoordinateFixture("Zurich", 47.3769d, 8.5417d, 57344d, -27d, 0.75d, false),
                new CoordinateFixture("antimeridian east crossing", 0d, 179.95d, 114688d, 0d, 1d, true),
                new CoordinateFixture("antimeridian west crossing", 10d, -179.95d, 114688d, 17d, 1d, true),
                new CoordinateFixture("high northern latitude", 78.2232d, 15.6469d, 114688d, 33d, 1d, false),
                new CoordinateFixture("equator", 0d, 0d, 57344d, 90d, 0.5d, false),
                new CoordinateFixture("southern hemisphere", -33.8688d, 151.2093d, 28672d, -45d, 2d, false)
            };
            for (int i = 0; i < coordinateFixtures.Length; i++)
            {
                CoordinateFixture fixture = coordinateFixtures[i];
                MapCoordinateContext context = MapCoordinateContext.CreateSquare(
                    new Wgs84Coordinate(fixture.Latitude, fixture.Longitude),
                    fixture.WidthMeters,
                    fixture.RotationDegrees,
                    fixture.HorizontalScale);

                LocalCoordinate centerLocal = context.RealToLocal(context.CenterWgs84);
                Check("10A center projects to origin " + fixture.Name,
                    Math.Abs(centerLocal.X) < 1e-8d && Math.Abs(centerLocal.Z) < 1e-8d, ref failures);

                LocalCoordinate east = new LocalCoordinate(Math.Min(1000d, fixture.WidthMeters / 8d), 0d);
                LocalCoordinate north = new LocalCoordinate(0d, Math.Min(1000d, fixture.WidthMeters / 8d));
                LocalCoordinate eastRoundTrip = context.RealToLocal(context.LocalToReal(east));
                LocalCoordinate northRoundTrip = context.RealToLocal(context.LocalToReal(north));
                Check("10A east axis remains +X " + fixture.Name,
                    eastRoundTrip.X > 0d && Math.Abs(eastRoundTrip.Z) < 0.001d, ref failures);
                Check("10A north axis remains +Z " + fixture.Name,
                    northRoundTrip.Z > 0d && Math.Abs(northRoundTrip.X) < 0.001d, ref failures);

                LocalCoordinate arbitrary = new LocalCoordinate(fixture.WidthMeters * 0.173d, -fixture.WidthMeters * 0.219d);
                Wgs84Coordinate realRoundTrip = context.LocalToReal(arbitrary);
                LocalCoordinate projectedRoundTrip = context.RealToLocal(realRoundTrip);
                double localRoundTripError = LocalDistance(arbitrary, projectedRoundTrip);
                checkpoint10aMaximumRoundTripErrorMeters = Math.Max(checkpoint10aMaximumRoundTripErrorMeters, localRoundTripError);
                Check("10A local/WGS84/local round-trip < 1 cm " + fixture.Name, localRoundTripError < 0.01d, ref failures);

                Cs2HorizontalCoordinate cs2 = context.LocalToCS2(arbitrary);
                LocalCoordinate localFromCs2 = context.CS2ToLocal(cs2);
                Check("10A rotation/scale inverse " + fixture.Name, LocalDistance(arbitrary, localFromCs2) < 1e-8d, ref failures);
                Wgs84Coordinate realViaCs2 = context.CS2ToReal(context.RealToCS2(realRoundTrip));
                LocalCoordinate realViaCs2Error = context.RealToLocal(realViaCs2);
                Check("10A WGS84/CS2/WGS84 round-trip < 1 cm " + fixture.Name,
                    LocalDistance(projectedRoundTrip, realViaCs2Error) < 0.01d, ref failures);

                Check("10A map boundary has four actual inverse-projected corners " + fixture.Name,
                    context.MapBoundaryLocal.Count == 4 && context.MapBoundaryWgs84.Count == 4, ref failures);
                bool cornersRoundTrip = true;
                for (int corner = 0; corner < 4; corner++)
                {
                    LocalCoordinate projectedCorner = context.RealToLocal(context.MapBoundaryWgs84[corner]);
                    if (LocalDistance(projectedCorner, context.MapBoundaryLocal[corner]) >= 0.01d)
                        cornersRoundTrip = false;
                }
                Check("10A all footprint corners round-trip < 1 cm " + fixture.Name, cornersRoundTrip, ref failures);

                bool envelopeContainsBoundary = true;
                for (int edge = 0; edge < 4; edge++)
                {
                    LocalCoordinate start = context.MapBoundaryLocal[edge];
                    LocalCoordinate end = context.MapBoundaryLocal[(edge + 1) % 4];
                    for (int sample = 0; sample <= 257; sample++)
                    {
                        double t = sample / 257d;
                        Wgs84Coordinate boundarySample = context.LocalToReal(new LocalCoordinate(
                            start.X + (end.X - start.X) * t,
                            start.Z + (end.Z - start.Z) * t));
                        if (!context.ProviderQueryEnvelope.Contains(boundarySample, 1e-8d))
                            envelopeContainsBoundary = false;
                    }
                }
                Check("10A provider envelope contains sampled actual footprint " + fixture.Name, envelopeContainsBoundary, ref failures);
                Check("10A antimeridian split classification " + fixture.Name,
                    context.ProviderQueryEnvelope.CrossesAntimeridian == fixture.ExpectAntimeridianSplit, ref failures);
                Check("10A antimeridian envelope never becomes near-global " + fixture.Name,
                    ProviderLongitudeSpan(context.ProviderQueryEnvelope) < 10d, ref failures);

                bool sideLengthsAcceptable = true;
                double sideTolerance = Math.Max(0.01d, fixture.WidthMeters * 2e-5d);
                for (int side = 0; side < 4; side++)
                {
                    Wgs84Coordinate sideStart = context.MapBoundaryWgs84[side];
                    Wgs84Coordinate sideEnd = context.MapBoundaryWgs84[(side + 1) % 4];
                    double geodesicSide = new EllipsoidalAeqdProjection(sideStart).Forward(sideEnd).DistanceFromOrigin;
                    if (Math.Abs(geodesicSide - fixture.WidthMeters) > sideTolerance)
                        sideLengthsAcceptable = false;
                }
                Check("10A geodesic square side distortion remains bounded " + fixture.Name, sideLengthsAcceptable, ref failures);

                string metadataA = context.ToCanonicalMetadata();
                string metadataB = MapCoordinateContext.CreateSquare(
                    new Wgs84Coordinate(fixture.Latitude, fixture.Longitude), fixture.WidthMeters,
                    fixture.RotationDegrees, fixture.HorizontalScale).ToCanonicalMetadata();
                Check("10A canonical metadata deterministic " + fixture.Name,
                    string.Equals(metadataA, metadataB, StringComparison.Ordinal), ref failures);
            }

            Check("10A equivalent longitudes normalize identically",
                new Wgs84Coordinate(12d, 180d) == new Wgs84Coordinate(12d, -180d)
                && new Wgs84Coordinate(12d, 540d) == new Wgs84Coordinate(12d, -180d)
                && new Wgs84Coordinate(12d, -540d) == new Wgs84Coordinate(12d, -180d), ref failures);
            Check("10A longitude normalization is deterministic around wrap",
                Math.Abs(Wgs84Coordinate.NormalizeLongitude(181d) + 179d) < 1e-12d
                && Math.Abs(Wgs84Coordinate.NormalizeLongitude(-181d) - 179d) < 1e-12d, ref failures);

            string equivalentMetadataA = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(10d, 179d), 14336d, 0d, 1d).ToCanonicalMetadata();
            string equivalentMetadataB = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(10d, 539d), 14336d, 360d, 1d).ToCanonicalMetadata();
            Check("10A logically equivalent longitude/rotation inputs canonicalize identically",
                string.Equals(equivalentMetadataA, equivalentMetadataB, StringComparison.Ordinal), ref failures);

            CultureInfo originalCulture = CultureInfo.CurrentCulture;
            try
            {
                MapCoordinateContext cultureContext = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(47.3769d, 8.5417d), 28672d, 12.5d, 1d);
                string invariantMetadata = cultureContext.ToCanonicalMetadata();
                CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
                Check("10A canonical metadata is locale independent",
                    string.Equals(invariantMetadata, cultureContext.ToCanonicalMetadata(), StringComparison.Ordinal), ref failures);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }

            CheckThrows<ArgumentOutOfRangeException>("10A rejects NaN latitude", () => new Wgs84Coordinate(double.NaN, 0d), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects infinite longitude", () => new Wgs84Coordinate(0d, double.PositiveInfinity), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects latitude outside WGS84 range", () => new Wgs84Coordinate(90.0001d, 0d), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects zero width", () => MapGeometryProfile.UnscaledSquare(0d), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects negative width", () => MapGeometryProfile.UnscaledSquare(-1d), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects unsupported huge width", () => MapGeometryProfile.UnscaledSquare(MapGeometryProfile.Phase1MaximumDimensionMeters + 1d), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects zero horizontal scale", () => MapGeometryProfile.ScaledSquare(14336d, 0d), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects NaN horizontal scale", () => MapGeometryProfile.ScaledSquare(14336d, double.NaN), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects infinite horizontal scale", () => MapGeometryProfile.ScaledSquare(14336d, double.PositiveInfinity), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects infinite dimension", () => MapGeometryProfile.UnscaledSquare(double.PositiveInfinity), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects zero height", () => new MapGeometryProfile(14336d, 0d, 14336d, 14336d), ref failures);
            CheckThrows<ArgumentOutOfRangeException>("10A rejects non-finite rotation", () => MapCoordinateContext.CreateSquare(new Wgs84Coordinate(0d, 0d), 14336d, double.NaN, 1d), ref failures);
            CheckThrows<NotSupportedException>("10A rejects pole-crossing/near-global provider envelopes", () => MapCoordinateContext.CreateSquare(new Wgs84Coordinate(89.9d, 0d), 114688d, 0d, 1d), ref failures);
            CheckThrows<ArgumentException>("10A rejects anisotropic hidden stretching", () => new MapGeometryProfile(14336d, 14336d, 14336d, 12000d), ref failures);
            Check("10A default unscaled map profile keeps real and CS2 metres equal",
                Math.Abs(MapGeometryProfile.UnscaledSquare(14336d).HorizontalScale - 1d) < 1e-15d, ref failures);

            Console.WriteLine("Checkpoint 10A maximum GeographicLib reference projection error (m): "
                + checkpoint10aMaximumReferenceErrorMeters.ToString("R", CultureInfo.InvariantCulture));
            Console.WriteLine("Checkpoint 10A maximum measured local round-trip error (m): "
                + checkpoint10aMaximumRoundTripErrorMeters.ToString("R", CultureInfo.InvariantCulture));

            Console.WriteLine(failures == 0
                ? "Coordinate and capability tests: PASS (" + s_checkCount + "/" + s_checkCount + ")"
                : "Coordinate and capability tests: FAIL (" + failures + " failures across " + s_checkCount + " checks)");
            if (failures != 0) throw new InvalidOperationException("Coordinate and capability tests failed.");
            return s_checkCount;
        }

        private sealed class ProjectionReferenceCase
        {
            public string Name { get; }
            public double CenterLatitude { get; }
            public double CenterLongitude { get; }
            public double AzimuthDegrees { get; }
            public double DistanceMeters { get; }
            public double EndpointLatitude { get; }
            public double EndpointLongitude { get; }

            public ProjectionReferenceCase(string name, double centerLatitude, double centerLongitude,
                double azimuthDegrees, double distanceMeters, double endpointLatitude, double endpointLongitude)
            {
                Name = name;
                CenterLatitude = centerLatitude;
                CenterLongitude = centerLongitude;
                AzimuthDegrees = azimuthDegrees;
                DistanceMeters = distanceMeters;
                EndpointLatitude = endpointLatitude;
                EndpointLongitude = endpointLongitude;
            }
        }

        private sealed class CoordinateFixture
        {
            public string Name { get; }
            public double Latitude { get; }
            public double Longitude { get; }
            public double WidthMeters { get; }
            public double RotationDegrees { get; }
            public double HorizontalScale { get; }
            public bool ExpectAntimeridianSplit { get; }

            public CoordinateFixture(string name, double latitude, double longitude, double widthMeters,
                double rotationDegrees, double horizontalScale, bool expectAntimeridianSplit)
            {
                Name = name;
                Latitude = latitude;
                Longitude = longitude;
                WidthMeters = widthMeters;
                RotationDegrees = rotationDegrees;
                HorizontalScale = horizontalScale;
                ExpectAntimeridianSplit = expectAntimeridianSplit;
            }
        }

        private static double LocalDistance(LocalCoordinate left, LocalCoordinate right)
        {
            double dx = left.X - right.X;
            double dz = left.Z - right.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private static double LongitudeDeltaDegrees(double left, double right)
        {
            return Wgs84Coordinate.NormalizeLongitude(left - right);
        }

        private static double ProviderLongitudeSpan(GeographicEnvelope envelope)
        {
            double span = 0d;
            for (int i = 0; i < envelope.LongitudeIntervals.Count; i++)
                span += envelope.LongitudeIntervals[i].EastDegrees - envelope.LongitudeIntervals[i].WestDegrees;
            return span;
        }

        private static void CheckThrows<TException>(string name, Action action, ref int failures)
            where TException : Exception
        {
            bool passed = false;
            try
            {
                action();
            }
            catch (TException)
            {
                passed = true;
            }
            catch
            {
                passed = false;
            }
            Check(name, passed, ref failures);
        }

        private static RailPrefabCapabilityCandidate RailCandidate()
        {
            return new RailPrefabCapabilityCandidate
            {
                StableId = "TrackPrefab:generic",
                DeterministicOrder = 10,
                HasPrefabData = true,
                HasNetData = true,
                HasPlaceableNetData = true,
                HasTrackData = true,
                HasNetGeometryData = true,
                TrackTypes = RailPrefabCapabilitySelector.TrainFlag,
                OnGround = true,
                RequiredLayerIncludesTrainTrack = true,
                ElevationMinimum = -50,
                ElevationMaximum = 50,
                EdgeLengthMinimum = 0,
                EdgeLengthMaximum = 300,
                Width = 12
            };
        }

        private static void Check(string name, bool condition, ref int failures)
        {
            s_checkCount++;
            if (!condition)
            {
                Console.WriteLine("FAIL  " + name);
                failures++;
            }
        }
    }
}
