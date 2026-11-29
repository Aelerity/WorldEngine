using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using WorldEngine.Core.Transport.Geometry;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Transport.Roads
{
    public enum RoadRequirementEvidenceKind
    {
        Unknown = 0,
        ExplicitSource = 1,
        Derived = 2,
        UnparsedSource = 3
    }

    public enum RoadFeatureRequirement
    {
        Unknown = 0,
        Absent = 1,
        Present = 2
    }

    public sealed class RoadRequirement
    {
        public RoadRequirement(
            string requirementId,
            string graphEdgeId,
            long sourceWayId,
            string fromNodeId,
            string toNodeId,
            TransportGraphNetworkFamily networkFamily,
            TransportModeClass modes,
            TransportOnewayDirection oneway,
            RoadRequirementEvidenceKind onewayEvidence,
            string highwayClass,
            string serviceSubtype,
            string junction,
            bool isBridge,
            bool isTunnel,
            int? layer,
            string covered,
            string location,
            bool boundaryClipped,
            GeometryDispositionKind geometryDisposition,
            int geometrySpanCount,
            int? totalLanes,
            RoadRequirementEvidenceKind totalLanesEvidence,
            int? forwardLanes,
            RoadRequirementEvidenceKind forwardLanesEvidence,
            int? backwardLanes,
            RoadRequirementEvidenceKind backwardLanesEvidence,
            int? bothWaysLanes,
            RoadRequirementEvidenceKind bothWaysLanesEvidence,
            double? widthMeters,
            RoadRequirementEvidenceKind widthEvidence,
            string widthRaw,
            double? maxSpeedKph,
            RoadRequirementEvidenceKind maxSpeedEvidence,
            string maxSpeedRaw,
            RoadFeatureRequirement sidewalks,
            RoadFeatureRequirement bicycleInfrastructure,
            RoadFeatureRequirement parking,
            RoadFeatureRequirement shoulder,
            RoadFeatureRequirement medianOrSeparated,
            bool integratedTramEvidence,
            bool bicycleModeEvidence,
            bool zoningPreferred,
            string access,
            string vehicleAccess,
            string motorVehicleAccess,
            string surface,
            string primaryName,
            string reference)
        {
            if (string.IsNullOrWhiteSpace(requirementId)) throw new ArgumentException("Road requirement ID is required.", nameof(requirementId));
            if (string.IsNullOrWhiteSpace(graphEdgeId)) throw new ArgumentException("Graph edge ID is required.", nameof(graphEdgeId));
            if (sourceWayId <= 0) throw new ArgumentOutOfRangeException(nameof(sourceWayId));
            if (string.IsNullOrWhiteSpace(fromNodeId) || string.IsNullOrWhiteSpace(toNodeId)) throw new ArgumentException("Road requirement endpoint IDs are required.");
            if (geometrySpanCount < 0) throw new ArgumentOutOfRangeException(nameof(geometrySpanCount));
            CheckPositive(totalLanes, nameof(totalLanes));
            CheckPositive(forwardLanes, nameof(forwardLanes));
            CheckPositive(backwardLanes, nameof(backwardLanes));
            if (bothWaysLanes.HasValue && bothWaysLanes.Value < 0) throw new ArgumentOutOfRangeException(nameof(bothWaysLanes));
            CheckFiniteNonNegative(widthMeters, nameof(widthMeters));
            CheckFiniteNonNegative(maxSpeedKph, nameof(maxSpeedKph));

            RequirementId = requirementId.Trim();
            GraphEdgeId = graphEdgeId.Trim();
            SourceWayId = sourceWayId;
            FromNodeId = fromNodeId.Trim();
            ToNodeId = toNodeId.Trim();
            NetworkFamily = networkFamily;
            Modes = modes;
            Oneway = oneway;
            OnewayEvidence = onewayEvidence;
            HighwayClass = highwayClass ?? string.Empty;
            ServiceSubtype = serviceSubtype ?? string.Empty;
            Junction = junction ?? string.Empty;
            IsBridge = isBridge;
            IsTunnel = isTunnel;
            Layer = layer;
            Covered = covered ?? string.Empty;
            Location = location ?? string.Empty;
            BoundaryClipped = boundaryClipped;
            GeometryDisposition = geometryDisposition;
            GeometrySpanCount = geometrySpanCount;
            TotalLanes = totalLanes;
            TotalLanesEvidence = totalLanesEvidence;
            ForwardLanes = forwardLanes;
            ForwardLanesEvidence = forwardLanesEvidence;
            BackwardLanes = backwardLanes;
            BackwardLanesEvidence = backwardLanesEvidence;
            BothWaysLanes = bothWaysLanes;
            BothWaysLanesEvidence = bothWaysLanesEvidence;
            WidthMeters = widthMeters;
            WidthEvidence = widthEvidence;
            WidthRaw = widthRaw ?? string.Empty;
            MaxSpeedKph = maxSpeedKph;
            MaxSpeedEvidence = maxSpeedEvidence;
            MaxSpeedRaw = maxSpeedRaw ?? string.Empty;
            Sidewalks = sidewalks;
            BicycleInfrastructure = bicycleInfrastructure;
            Parking = parking;
            Shoulder = shoulder;
            MedianOrSeparated = medianOrSeparated;
            IntegratedTramEvidence = integratedTramEvidence;
            BicycleModeEvidence = bicycleModeEvidence;
            ZoningPreferred = zoningPreferred;
            Access = access ?? string.Empty;
            VehicleAccess = vehicleAccess ?? string.Empty;
            MotorVehicleAccess = motorVehicleAccess ?? string.Empty;
            Surface = surface ?? string.Empty;
            PrimaryName = primaryName ?? string.Empty;
            Reference = reference ?? string.Empty;
        }

        public string RequirementId { get; }
        public string GraphEdgeId { get; }
        public long SourceWayId { get; }
        public string FromNodeId { get; }
        public string ToNodeId { get; }
        public TransportGraphNetworkFamily NetworkFamily { get; }
        public TransportModeClass Modes { get; }
        public TransportOnewayDirection Oneway { get; }
        public RoadRequirementEvidenceKind OnewayEvidence { get; }
        public string HighwayClass { get; }
        public string ServiceSubtype { get; }
        public string Junction { get; }
        public bool IsBridge { get; }
        public bool IsTunnel { get; }
        public int? Layer { get; }
        public string Covered { get; }
        public string Location { get; }
        public bool BoundaryClipped { get; }
        public GeometryDispositionKind GeometryDisposition { get; }
        public int GeometrySpanCount { get; }
        public int? TotalLanes { get; }
        public RoadRequirementEvidenceKind TotalLanesEvidence { get; }
        public int? ForwardLanes { get; }
        public RoadRequirementEvidenceKind ForwardLanesEvidence { get; }
        public int? BackwardLanes { get; }
        public RoadRequirementEvidenceKind BackwardLanesEvidence { get; }
        public int? BothWaysLanes { get; }
        public RoadRequirementEvidenceKind BothWaysLanesEvidence { get; }
        public double? WidthMeters { get; }
        public RoadRequirementEvidenceKind WidthEvidence { get; }
        public string WidthRaw { get; }
        public double? MaxSpeedKph { get; }
        public RoadRequirementEvidenceKind MaxSpeedEvidence { get; }
        public string MaxSpeedRaw { get; }
        public RoadFeatureRequirement Sidewalks { get; }
        public RoadFeatureRequirement BicycleInfrastructure { get; }
        public RoadFeatureRequirement Parking { get; }
        public RoadFeatureRequirement Shoulder { get; }
        public RoadFeatureRequirement MedianOrSeparated { get; }
        public bool IntegratedTramEvidence { get; }
        public bool BicycleModeEvidence { get; }
        public bool ZoningPreferred { get; }
        public string Access { get; }
        public string VehicleAccess { get; }
        public string MotorVehicleAccess { get; }
        public string Surface { get; }
        public string PrimaryName { get; }
        public string Reference { get; }
        public bool IsMajorHighway => RoadRequirementCompiler.IsMajorHighwayClass(HighwayClass);
        public bool IsRamp => RoadRequirementCompiler.IsLinkClass(HighwayClass);
        public bool IsRoundabout => StringComparer.OrdinalIgnoreCase.Equals(Junction, "roundabout");

        public string ToCanonicalMetadata(bool includeNames = false)
        {
            StringBuilder b = new StringBuilder();
            A(b, "id", RequirementId); A(b, "edge", GraphEdgeId); A(b, "way", SourceWayId.ToString(CultureInfo.InvariantCulture));
            A(b, "from", FromNodeId); A(b, "to", ToNodeId); A(b, "family", ((int)NetworkFamily).ToString(CultureInfo.InvariantCulture));
            A(b, "modes", ((int)Modes).ToString(CultureInfo.InvariantCulture)); A(b, "oneway", ((int)Oneway).ToString(CultureInfo.InvariantCulture)); A(b, "onewayEvidence", ((int)OnewayEvidence).ToString(CultureInfo.InvariantCulture));
            A(b, "highway", HighwayClass); A(b, "service", ServiceSubtype); A(b, "junction", Junction);
            A(b, "bridge", IsBridge ? "1" : "0"); A(b, "tunnel", IsTunnel ? "1" : "0"); A(b, "layer", Layer.HasValue ? Layer.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);
            A(b, "covered", Covered); A(b, "location", Location); A(b, "boundary", BoundaryClipped ? "1" : "0"); A(b, "geometryDisposition", ((int)GeometryDisposition).ToString(CultureInfo.InvariantCulture)); A(b, "spanCount", GeometrySpanCount.ToString(CultureInfo.InvariantCulture));
            V(b, "lanes", TotalLanes, TotalLanesEvidence); V(b, "lanesForward", ForwardLanes, ForwardLanesEvidence); V(b, "lanesBackward", BackwardLanes, BackwardLanesEvidence); V(b, "lanesBoth", BothWaysLanes, BothWaysLanesEvidence);
            D(b, "widthMeters", WidthMeters, WidthEvidence, WidthRaw); D(b, "speedKph", MaxSpeedKph, MaxSpeedEvidence, MaxSpeedRaw);
            A(b, "sidewalk", ((int)Sidewalks).ToString(CultureInfo.InvariantCulture)); A(b, "bicycleInfrastructure", ((int)BicycleInfrastructure).ToString(CultureInfo.InvariantCulture)); A(b, "parking", ((int)Parking).ToString(CultureInfo.InvariantCulture)); A(b, "shoulder", ((int)Shoulder).ToString(CultureInfo.InvariantCulture)); A(b, "median", ((int)MedianOrSeparated).ToString(CultureInfo.InvariantCulture));
            A(b, "tramEvidence", IntegratedTramEvidence ? "1" : "0"); A(b, "bicycleModeEvidence", BicycleModeEvidence ? "1" : "0"); A(b, "zoningPreferred", ZoningPreferred ? "1" : "0");
            A(b, "access", Access); A(b, "vehicle", VehicleAccess); A(b, "motorVehicle", MotorVehicleAccess); A(b, "surface", Surface);
            if (includeNames) { A(b, "name", PrimaryName); A(b, "ref", Reference); }
            return b.ToString();
        }

        public static RoadRequirement CreateSynthetic(
            string id,
            string highwayClass,
            TransportOnewayDirection oneway,
            int? totalLanes = null,
            int? forwardLanes = null,
            int? backwardLanes = null,
            double? widthMeters = null,
            double? speedKph = null,
            RoadFeatureRequirement sidewalks = RoadFeatureRequirement.Unknown,
            RoadFeatureRequirement bicycle = RoadFeatureRequirement.Unknown,
            RoadFeatureRequirement parking = RoadFeatureRequirement.Unknown,
            RoadFeatureRequirement median = RoadFeatureRequirement.Unknown,
            bool tram = false,
            bool bridge = false,
            bool tunnel = false,
            string service = "",
            string junction = "")
        {
            return new RoadRequirement(id, "synthetic:" + id, 1, "synthetic:from", "synthetic:to", TransportGraphNetworkFamily.Road,
                TransportModeClass.MotorRoad | (tram ? TransportModeClass.Tram : 0) | (bicycle == RoadFeatureRequirement.Present ? TransportModeClass.Bicycle : 0),
                oneway, RoadRequirementEvidenceKind.ExplicitSource, highwayClass, service, junction, bridge, tunnel, null, string.Empty, string.Empty, false, GeometryDispositionKind.Prepared, 1,
                totalLanes, totalLanes.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown,
                forwardLanes, forwardLanes.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown,
                backwardLanes, backwardLanes.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown,
                null, RoadRequirementEvidenceKind.Unknown,
                widthMeters, widthMeters.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown, string.Empty,
                speedKph, speedKph.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown, string.Empty,
                sidewalks, bicycle, parking, RoadFeatureRequirement.Unknown, median, tram, bicycle == RoadFeatureRequirement.Present,
                !RoadRequirementCompiler.IsMajorHighwayClass(highwayClass) && !RoadRequirementCompiler.IsLinkClass(highwayClass),
                string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        private static void CheckPositive(int? value, string name) { if (value.HasValue && value.Value <= 0) throw new ArgumentOutOfRangeException(name); }
        private static void CheckFiniteNonNegative(double? value, string name) { if (value.HasValue && (double.IsNaN(value.Value) || double.IsInfinity(value.Value) || value.Value < 0d)) throw new ArgumentOutOfRangeException(name); }
        private static void V(StringBuilder b, string key, int? value, RoadRequirementEvidenceKind evidence) { A(b, key, value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : string.Empty); A(b, key + "Evidence", ((int)evidence).ToString(CultureInfo.InvariantCulture)); }
        private static void D(StringBuilder b, string key, double? value, RoadRequirementEvidenceKind evidence, string raw) { A(b, key, value.HasValue ? value.Value.ToString("R", CultureInfo.InvariantCulture) : string.Empty); A(b, key + "Evidence", ((int)evidence).ToString(CultureInfo.InvariantCulture)); A(b, key + "Raw", raw); }
        private static void A(StringBuilder b, string key, string value) { b.Append(key).Append('=').Append(E(value)).Append('\n'); }
        private static string E(string value) => (value ?? string.Empty).Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");
    }

    public sealed class RoadRequirementSet
    {
        private readonly RoadRequirement[] _requirements;
        public RoadRequirementSet(IEnumerable<RoadRequirement> requirements)
        {
            if (requirements == null) throw new ArgumentNullException(nameof(requirements));
            _requirements = requirements.OrderBy(x => x.RequirementId, StringComparer.Ordinal).ToArray();
            for (int i = 1; i < _requirements.Length; i++)
                if (StringComparer.Ordinal.Equals(_requirements[i - 1].RequirementId, _requirements[i].RequirementId))
                    throw new InvalidOperationException("Duplicate road requirement ID: " + _requirements[i].RequirementId);
            Requirements = Array.AsReadOnly(_requirements);
        }
        public IReadOnlyList<RoadRequirement> Requirements { get; }
        public string ToCanonicalMetadata() => string.Join("\n---\n", _requirements.Select(x => x.ToCanonicalMetadata(false)));
    }
}
