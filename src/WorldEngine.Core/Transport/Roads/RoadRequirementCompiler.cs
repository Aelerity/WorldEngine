using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Transport.Geometry;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Transport.Roads
{
    public sealed class RoadRequirementCompilationException : InvalidOperationException
    {
        public RoadRequirementCompilationException(string message) : base(message) { }
    }

    public sealed class RoadRequirementCompiler
    {
        public RoadRequirementSet Compile(TransportDataset source, CanonicalTransportGraph graph, TransportGeometryPlan geometry)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (geometry == null) throw new ArgumentNullException(nameof(geometry));
            string graphIdentity = TransportGeometryIdentity.Sha256(graph.ToCanonicalMetadata());
            if (!StringComparer.Ordinal.Equals(graphIdentity, geometry.SourceGraphIdentity))
                throw new RoadRequirementCompilationException("13B geometry source graph identity does not match the supplied 13A graph.");
            if (!StringComparer.Ordinal.Equals(graph.CoordinateContextMetadata, geometry.CoordinateContextMetadata))
                throw new RoadRequirementCompilationException("13A/13B coordinate-context metadata mismatch.");

            Dictionary<long, TransportWay> ways = new Dictionary<long, TransportWay>();
            foreach (TransportWay way in source.Ways)
            {
                if (ways.ContainsKey(way.OsmWayId)) throw new RoadRequirementCompilationException("Duplicate source way ID: " + way.OsmWayId.ToString(CultureInfo.InvariantCulture));
                ways.Add(way.OsmWayId, way);
            }
            Dictionary<string, TransportGeometryEdge> geometryByEdge = new Dictionary<string, TransportGeometryEdge>(StringComparer.Ordinal);
            foreach (TransportGeometryEdge edge in geometry.Edges)
            {
                if (geometryByEdge.ContainsKey(edge.GraphEdgeId)) throw new RoadRequirementCompilationException("Duplicate geometry graph-edge identity: " + edge.GraphEdgeId);
                geometryByEdge.Add(edge.GraphEdgeId, edge);
            }
            HashSet<string> graphEdgeIds = new HashSet<string>(graph.Edges.Select(x => x.StableId), StringComparer.Ordinal);

            List<RoadRequirement> result = new List<RoadRequirement>();
            foreach (TransportGraphEdge edge in graph.Edges)
            {
                if (edge.NetworkFamily != TransportGraphNetworkFamily.Road) continue;
                if (!geometryByEdge.TryGetValue(edge.StableId, out TransportGeometryEdge? prepared))
                    throw new RoadRequirementCompilationException("Missing 13B geometry for road graph edge: " + edge.StableId);
                if (prepared.SourceWayId != edge.SourceWayId
                    || !StringComparer.Ordinal.Equals(prepared.FromNodeId, edge.FromNodeId)
                    || !StringComparer.Ordinal.Equals(prepared.ToNodeId, edge.ToNodeId)
                    || prepared.NetworkFamily != edge.NetworkFamily
                    || prepared.Modes != edge.Modes
                    || prepared.Oneway != edge.Oneway)
                    throw new RoadRequirementCompilationException("13A/13B lineage mismatch for road graph edge: " + edge.StableId);
                if (!ways.TryGetValue(edge.SourceWayId, out TransportWay? way))
                    throw new RoadRequirementCompilationException("Missing 12A source way for road graph edge " + edge.StableId + ": " + edge.SourceWayId.ToString(CultureInfo.InvariantCulture));
                if ((way.Semantics.Modes & TransportModeClass.MotorRoad) == 0)
                    throw new RoadRequirementCompilationException("13A road edge references a 12A source way without MotorRoad semantics: " + edge.StableId);

                TransportWaySemantics s = way.Semantics;
                ParseDistanceMeters(s.Width, out double? width, out RoadRequirementEvidenceKind widthEvidence);
                ParseSpeedKph(s.MaxSpeed, out double? speed, out RoadRequirementEvidenceKind speedEvidence);
                RoadFeatureRequirement sidewalk = Feature(s.Sidewalk);
                RoadFeatureRequirement cycle = DirectionalFeature(s.Cycleway, s.CyclewayLeft, s.CyclewayRight, s.CyclewayBoth);
                RoadFeatureRequirement parking = PairedFeature(s.ParkingLaneLeft, s.ParkingLaneRight, s.ParkingLaneBoth);
                RoadFeatureRequirement shoulder = Feature(s.Shoulder);
                RoadFeatureRequirement median = Feature(s.Median);
                bool tram = (s.Modes & TransportModeClass.Tram) != 0;
                bool bicycle = cycle == RoadFeatureRequirement.Present || ExplicitTruthyTag(way.Tags, "bicycle");
                bool zoningPreferred = ZoningPreferred(s.Highway, s.Service) && !ExplicitlyDenied(s.Access) && !ExplicitlyDenied(s.MotorVehicle);
                result.Add(new RoadRequirement(
                    "roadreq:" + edge.StableId,
                    edge.StableId,
                    edge.SourceWayId,
                    edge.FromNodeId,
                    edge.ToNodeId,
                    edge.NetworkFamily,
                    edge.Modes,
                    edge.Oneway,
                    OnewayEvidence(s),
                    s.Highway,
                    s.Service,
                    s.Junction,
                    edge.IsBridge,
                    edge.IsTunnel,
                    edge.Layer,
                    edge.Covered,
                    edge.Location,
                    edge.BoundaryClipped,
                    prepared.Disposition,
                    prepared.Spans.Count,
                    s.Lanes,
                    s.Lanes.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown,
                    s.LanesForward,
                    s.LanesForward.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown,
                    s.LanesBackward,
                    s.LanesBackward.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown,
                    s.LanesBothWays,
                    s.LanesBothWays.HasValue ? RoadRequirementEvidenceKind.ExplicitSource : RoadRequirementEvidenceKind.Unknown,
                    width,
                    widthEvidence,
                    s.Width,
                    speed,
                    speedEvidence,
                    s.MaxSpeed,
                    sidewalk,
                    cycle,
                    parking,
                    shoulder,
                    median,
                    tram,
                    bicycle,
                    zoningPreferred,
                    s.Access,
                    s.Vehicle,
                    s.MotorVehicle,
                    s.Surface,
                    s.Name,
                    s.Reference));
            }

            foreach (TransportGeometryEdge extra in geometry.Edges)
            {
                if (extra.NetworkFamily == TransportGraphNetworkFamily.Road && !graphEdgeIds.Contains(extra.GraphEdgeId))
                    throw new RoadRequirementCompilationException("13B contains a road geometry edge not present in 13A: " + extra.GraphEdgeId);
            }
            return new RoadRequirementSet(result);
        }

        public static bool IsMajorHighwayClass(string highway)
        {
            return Equal(highway, "motorway") || Equal(highway, "trunk");
        }

        public static bool IsLinkClass(string highway)
        {
            return !string.IsNullOrEmpty(highway) && highway.EndsWith("_link", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsUrbanLocalClass(string highway)
        {
            return Equal(highway, "residential") || Equal(highway, "living_street") || Equal(highway, "unclassified") || Equal(highway, "service") || Equal(highway, "tertiary") || Equal(highway, "secondary") || Equal(highway, "primary");
        }

        private static bool ZoningPreferred(string highway, string service)
        {
            if (Equal(highway, "residential") || Equal(highway, "living_street") || Equal(highway, "unclassified")
                || Equal(highway, "tertiary") || Equal(highway, "secondary") || Equal(highway, "primary") || Equal(highway, "road")) return true;
            if (!Equal(highway, "service")) return false;
            return Equal(service, "alley") || string.IsNullOrWhiteSpace(service);
        }

        public static void ParseSpeedKph(string raw, out double? valueKph, out RoadRequirementEvidenceKind evidence)
        {
            valueKph = null;
            if (string.IsNullOrWhiteSpace(raw)) { evidence = RoadRequirementEvidenceKind.Unknown; return; }
            string text = raw.Trim().ToLowerInvariant();
            double multiplier = 1d;
            if (text.EndsWith("mph", StringComparison.Ordinal)) { multiplier = 1.609344d; text = text.Substring(0, text.Length - 3).Trim(); }
            else if (text.EndsWith("km/h", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 4).Trim();
            else if (text.EndsWith("kph", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 3).Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && parsed > 0d && !double.IsInfinity(parsed) && !double.IsNaN(parsed))
            {
                valueKph = parsed * multiplier;
                evidence = RoadRequirementEvidenceKind.ExplicitSource;
                return;
            }
            evidence = RoadRequirementEvidenceKind.UnparsedSource;
        }

        public static void ParseDistanceMeters(string raw, out double? valueMeters, out RoadRequirementEvidenceKind evidence)
        {
            valueMeters = null;
            if (string.IsNullOrWhiteSpace(raw)) { evidence = RoadRequirementEvidenceKind.Unknown; return; }
            string text = raw.Trim().ToLowerInvariant();
            double multiplier = 1d;
            if (text.EndsWith("meters", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 6).Trim();
            else if (text.EndsWith("meter", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 5).Trim();
            else if (text.EndsWith("m", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 1).Trim();
            else if (text.EndsWith("ft", StringComparison.Ordinal)) { multiplier = 0.3048d; text = text.Substring(0, text.Length - 2).Trim(); }
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && parsed > 0d && !double.IsInfinity(parsed) && !double.IsNaN(parsed))
            {
                valueMeters = parsed * multiplier;
                evidence = RoadRequirementEvidenceKind.ExplicitSource;
                return;
            }
            evidence = RoadRequirementEvidenceKind.UnparsedSource;
        }

        public static RoadFeatureRequirement Feature(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return RoadFeatureRequirement.Unknown;
            string value = raw.Trim();
            if (Equal(value, "no") || Equal(value, "none") || Equal(value, "false") || Equal(value, "0")) return RoadFeatureRequirement.Absent;
            return RoadFeatureRequirement.Present;
        }

        private static RoadFeatureRequirement DirectionalFeature(string overall, string left, string right, string both)
        {
            RoadFeatureRequirement aggregate = Feature(overall);
            RoadFeatureRequirement bothSides = Feature(both);
            RoadFeatureRequirement leftSide = Feature(left);
            RoadFeatureRequirement rightSide = Feature(right);
            if (aggregate == RoadFeatureRequirement.Present || bothSides == RoadFeatureRequirement.Present || leftSide == RoadFeatureRequirement.Present || rightSide == RoadFeatureRequirement.Present) return RoadFeatureRequirement.Present;
            if (aggregate == RoadFeatureRequirement.Absent || bothSides == RoadFeatureRequirement.Absent) return RoadFeatureRequirement.Absent;
            if (leftSide == RoadFeatureRequirement.Absent && rightSide == RoadFeatureRequirement.Absent) return RoadFeatureRequirement.Absent;
            return RoadFeatureRequirement.Unknown;
        }

        private static RoadFeatureRequirement PairedFeature(string left, string right, string both)
        {
            RoadFeatureRequirement bothSides = Feature(both);
            RoadFeatureRequirement leftSide = Feature(left);
            RoadFeatureRequirement rightSide = Feature(right);
            if (bothSides == RoadFeatureRequirement.Present || leftSide == RoadFeatureRequirement.Present || rightSide == RoadFeatureRequirement.Present) return RoadFeatureRequirement.Present;
            if (bothSides == RoadFeatureRequirement.Absent) return RoadFeatureRequirement.Absent;
            if (leftSide == RoadFeatureRequirement.Absent && rightSide == RoadFeatureRequirement.Absent) return RoadFeatureRequirement.Absent;
            return RoadFeatureRequirement.Unknown;
        }

        private static RoadRequirementEvidenceKind OnewayEvidence(TransportWaySemantics semantics)
        {
            if (!string.IsNullOrWhiteSpace(semantics.OnewayRaw)) return RoadRequirementEvidenceKind.ExplicitSource;
            if (semantics.IsRoundabout && semantics.Oneway == TransportOnewayDirection.Forward) return RoadRequirementEvidenceKind.Derived;
            return RoadRequirementEvidenceKind.Unknown;
        }

        private static bool ExplicitTruthyTag(IReadOnlyList<TransportTag> tags, string key)
        {
            for (int i = 0; i < tags.Count; i++)
            {
                if (!StringComparer.Ordinal.Equals(tags[i].Key, key)) continue;
                string value = tags[i].Value;
                return Equal(value, "yes") || Equal(value, "true") || Equal(value, "1") || Equal(value, "designated") || Equal(value, "permissive");
            }
            return false;
        }

        private static bool ExplicitlyDenied(string value) => Equal(value, "no") || Equal(value, "private");
        private static bool Equal(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a ?? string.Empty, b);
    }
}
