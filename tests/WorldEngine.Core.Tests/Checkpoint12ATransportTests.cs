using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.Caching;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Health;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Providers.Ranking;
using WorldEngine.Core.Providers.Registry;

namespace WorldEngine.Core.Tests
{
internal static class Checkpoint12ATransportTests
{
    private static int _passed, _total;
    private static readonly DateTimeOffset FixedCreated = new DateTimeOffset(2026, 8, 16, 7, 0, 0, TimeSpan.Zero);

    public static int Run()
    {
        ParserSemanticTests();
        TopologyIdentityTests();
        RelationTests();
        ExplicitAreaWayTests();
        ParserFailureAndDeterminismTests();
        ProviderPlanningTests();
        ProviderAcquisitionTests().GetAwaiter().GetResult();

        Console.WriteLine("Checkpoint 12A canonical OSM transport tests: PASS (" + _passed + "/" + _total + ")");
        return _total;
    }

    private static void ExplicitAreaWayTests()
    {
        string xml = "<osm version=\"0.6\">"
            + "<node id=\"1\" lat=\"43\" lon=\"7\"/><node id=\"2\" lat=\"43.0001\" lon=\"7\"/>"
            + "<node id=\"3\" lat=\"43.0001\" lon=\"7.0001\"/><node id=\"4\" lat=\"43\" lon=\"7.0001\"/>"
            + "<way id=\"10\"><nd ref=\"1\"/><nd ref=\"2\"/><nd ref=\"3\"/><nd ref=\"4\"/><nd ref=\"1\"/><tag k=\"area\" v=\"yes\"/><tag k=\"highway\" v=\"pedestrian\"/></way>"
            + "<way id=\"11\"><nd ref=\"4\"/><nd ref=\"1\"/><tag k=\"highway\" v=\"steps\"/><tag k=\"tunnel\" v=\"yes\"/><tag k=\"layer\" v=\"-1\"/></way>"
            + "</osm>";
        TransportDataset data = Parse(xml);
        C(data.Ways.Count == 1 && data.Ways[0].OsmWayId == 11 && data.Ways[0].Semantics.IsTunnel,
            "12A explicit highway area polygon is excluded from linear topology while the true tunnel path remains represented");
        C(data.Dispositions.Any(x => x.ElementType == TransportSourceElementType.Way && x.SourceId == 10
            && x.Disposition == TransportSourceDispositionKind.SkippedByPolicy && x.Reason == "non-linear-highway-area"),
            "12A excluded highway area carries an explicit non-linear source disposition");
    }

    private static void ParserSemanticTests()
    {
        TransportDataset data = Parse(FixtureXml(false));
        TransportWay residential = data.GetWay(100);
        C(residential.SourceIdentity.StableId == "openstreetmap:way:100", "12A stable OSM way identity preserved");
        C(residential.OrderedNodeIds.SequenceEqual(new long[] { 1, 3, 4 }), "12A ordered way node references preserved exactly");
        C(residential.Semantics.Highway == "residential" && residential.Semantics.Lanes == 2, "12A residential highway and lane semantics parsed");
        C(residential.Semantics.Name == "Main Street" && residential.Semantics.OfficialName == "Main Street Official" && residential.Semantics.AlternateName == "Old Main" && residential.Semantics.Reference == "CR 7", "12A source street identity preserves name official alt and ref");
        StreetIdentity streetIdentity = data.GetStreetIdentity(100);
        C(streetIdentity.SourceWayIds.SequenceEqual(new long[] { 100 }) && streetIdentity.RouteReferences.SequenceEqual(new[] { "BUS X", "US 50" }), "12A source street identity enriches direct name/ref with deterministic route refs");
        C(residential.Semantics.MaxSpeed == "30 mph" && residential.Semantics.Surface == "asphalt" && residential.Semantics.Sidewalk == "both", "12A maxspeed surface and sidewalk semantics retained");
        C(residential.Tags.Any(x => x.Key == "worldengine:unknown-test" && x.Value == "keep-me"), "12A unknown OSM tags are preserved");
        C(data.Nodes.All(n => data.Dispositions.Any(d => d.ElementType == TransportSourceElementType.Node && d.SourceId == n.OsmNodeId && d.Disposition == TransportSourceDispositionKind.Represented))
            && data.Ways.All(w => data.Dispositions.Any(d => d.ElementType == TransportSourceElementType.Way && d.SourceId == w.OsmWayId && d.Disposition == TransportSourceDispositionKind.Represented))
            && data.Relations.All(r => data.Dispositions.Any(d => d.ElementType == TransportSourceElementType.Relation && d.SourceId == r.OsmRelationId && d.Disposition == TransportSourceDispositionKind.Represented)), "12A every canonical source feature carries an explicit represented disposition");

        TransportWay forward = data.GetWay(101);
        TransportWay reverse = data.GetWay(102);
        C(forward.Semantics.Oneway == TransportOnewayDirection.Forward, "12A oneway=yes parses as forward");
        C(reverse.Semantics.Oneway == TransportOnewayDirection.Reverse && reverse.OrderedNodeIds.SequenceEqual(new long[] { 3, 6 }), "12A oneway=-1 preserves source order and explicit reverse direction");
        C(data.GetWay(107).Semantics.Oneway == TransportOnewayDirection.Bidirectional, "12A oneway=no parses as explicitly bidirectional");

        TransportWay directional = data.GetWay(103);
        C(directional.Semantics.Lanes == 5 && directional.Semantics.LanesForward == 3 && directional.Semantics.LanesBackward == 1 && directional.Semantics.LanesBothWays == 1, "12A directional lane fields retained independently");
        C(directional.Semantics.Shoulder == "right" && directional.Semantics.Width == "18.5" && directional.Semantics.ParkingLaneRight == "parallel" && directional.Semantics.Median == "yes", "12A width shoulder parking and median semantics retained");
        C(directional.Semantics.Access == "yes" && directional.Semantics.Vehicle == "yes" && directional.Semantics.MotorVehicle == "designated", "12A access vehicle and motor_vehicle semantics retained");

        TransportWay bridge = data.GetWay(106);
        TransportWay tunnel = data.GetWay(108);
        TransportWay layered = data.GetWay(109);
        C(bridge.Semantics.IsBridge && bridge.Semantics.Bridge == "viaduct" && bridge.Semantics.Layer == 1, "12A bridge type and positive layer semantics retained");
        C(tunnel.Semantics.IsTunnel && tunnel.Semantics.Layer == -1, "12A tunnel and negative layer semantics retained");
        C(layered.Semantics.Layer == 2 && layered.Semantics.Level == "3" && layered.Semantics.Covered == "yes" && layered.Semantics.Ford == "no", "12A layer level covered and ford semantics retained");

        TransportWay roundabout = data.GetWay(110);
        C(roundabout.Semantics.IsRoundabout && roundabout.Semantics.Oneway == TransportOnewayDirection.Forward, "12A roundabout infers forward oneway when tag is omitted");
        C(data.GetWay(111).Semantics.Highway == "motorway_link", "12A motorway_link ramp classification retained without collapsing to parent road class");
        C(data.GetWay(112).Semantics.Service == "driveway", "12A service subtype retained");

        TransportWay cycle = data.GetWay(113);
        C((cycle.Semantics.Modes & TransportModeClass.Bicycle) != 0 && cycle.Semantics.Cycleway == "lane" && cycle.Semantics.CyclewayLeft == "lane" && cycle.Semantics.CyclewayRight == "track" && cycle.Semantics.CyclewayBoth == "shared_lane", "12A dedicated bicycle and generic/directional cycleway semantics retained");
        C((data.GetWay(114).Semantics.Modes & TransportModeClass.Pedestrian) != 0, "12A pedestrian footway classification retained");
        C((data.GetWay(115).Semantics.Modes & TransportModeClass.Rail) != 0 && data.GetWay(115).Semantics.Railway == "rail", "12A heavy railway source feature retained");
        C((data.GetWay(116).Semantics.Modes & TransportModeClass.Tram) != 0 && data.GetWay(116).Semantics.Railway == "tram", "12A tram source feature retained");
        C(data.Dispositions.Any(x => x.ElementType == TransportSourceElementType.Way && x.SourceId == 117 && x.Disposition == TransportSourceDispositionKind.SkippedByPolicy)
            && data.Dispositions.Any(x => x.ElementType == TransportSourceElementType.Way && x.SourceId == 118 && x.Disposition == TransportSourceDispositionKind.SkippedByPolicy)
            && data.Dispositions.Any(x => x.ElementType == TransportSourceElementType.Way && x.SourceId == 119 && x.Disposition == TransportSourceDispositionKind.SkippedByPolicy)
            && !data.Ways.Any(x => x.OsmWayId == 118)
            && !data.Ways.Any(x => x.OsmWayId == 119)
            && !data.IsRelationMemberResolved(data.GetRelation(206).OrderedMembers.Single()),
            "12A non-transport, inactive rail, and railway metadata polygons remain explicit skipped dispositions even when a route relation references them");
    }

    private static void TopologyIdentityTests()
    {
        TransportDataset data = Parse(FixtureXml(false));
        C(data.GetNode(3).SourceIdentity.StableId == "openstreetmap:node:3", "12A stable shared OSM node identity preserved");
        C(data.GetWay(100).OrderedNodeIds.Contains(3) && data.GetWay(101).OrderedNodeIds.Contains(3) && data.GetWay(102).OrderedNodeIds.Contains(3), "12A shared source intersection node remains shared by ID");
        C(data.GetWay(104).OsmWayId != data.GetWay(105).OsmWayId && data.GetWay(104).OrderedNodeIds[0] != data.GetWay(105).OrderedNodeIds[0], "12A dual carriageway source ways remain distinct");
        C(data.GetNode(7).Coordinate == data.GetNode(9).Coordinate && data.GetNode(8).Coordinate == data.GetNode(10).Coordinate, "12A coincident dual-carriageway geometry does not collapse source node identity");
        C(!data.GetWay(106).OrderedNodeIds.Intersect(data.GetWay(107).OrderedNodeIds).Any(), "12A geometrically crossing bridge and surface road remain topologically distinct");
        C(!data.GetWay(108).OrderedNodeIds.Intersect(data.GetWay(107).OrderedNodeIds).Any(), "12A tunnel crossing remains topologically distinct from surface road");
        C(data.GetWay(106).Semantics.Layer != data.GetWay(107).Semantics.Layer && data.GetWay(108).Semantics.Layer != data.GetWay(107).Semantics.Layer, "12A same-area crossings retain independent grade layer semantics");
        C(data.Nodes.Select(x => x.OsmNodeId).SequenceEqual(data.Nodes.Select(x => x.OsmNodeId).OrderBy(x => x)), "12A canonical node ordering is stable source-ID order");
        C(data.Ways.Select(x => x.OsmWayId).SequenceEqual(data.Ways.Select(x => x.OsmWayId).OrderBy(x => x)), "12A canonical way ordering is stable source-ID order");
    }

    private static void RelationTests()
    {
        TransportDataset data = Parse(FixtureXml(false));
        TransportRelation restriction = data.GetRelation(200);
        C(restriction.SourceIdentity.StableId == "openstreetmap:relation:200", "12A stable OSM relation identity preserved");
        C(restriction.Semantics.IsRestriction && restriction.Semantics.Restriction == "no_left_turn", "12A turn restriction semantics retained without solving topology");
        C(restriction.OrderedMembers.Count == 3 && restriction.OrderedMembers[0].Role == "from" && restriction.OrderedMembers[1].Role == "via" && restriction.OrderedMembers[2].Role == "to", "12A turn restriction member order and roles preserved");
        TransportRelation route = data.GetRelation(201);
        C(route.Semantics.IsRoute && route.Semantics.Route == "road" && route.Semantics.Reference == "US 50" && route.Semantics.Name == "US Route 50", "12A route relation semantics and identity fields retained");
        C(route.OrderedMembers.Select(x => x.Reference).SequenceEqual(new long[] { 100, 103 }), "12A route relation ordered members retained");
        TransportRelation externalRoute = data.GetRelation(204);
        C(externalRoute.OrderedMembers.Select(x => x.Reference).SequenceEqual(new long[] { 100, 99999 }) && !data.IsRelationMemberResolved(externalRoute.OrderedMembers[1]), "12A long route relation preserves ordered external member IDs without downloading remote geometry");
        TransportRelation tramRoute = data.GetRelation(202);
        C(tramRoute.Semantics.Route == "tram" && tramRoute.OrderedMembers.Single().Reference == 116, "12A public transport route relation retains tram member reference");
        TransportRelation routeMaster = data.GetRelation(205);
        C(routeMaster.Semantics.IsRoute && routeMaster.Semantics.RouteMaster == "road" && routeMaster.OrderedMembers.Single().MemberType == TransportRelationMemberType.Relation && routeMaster.OrderedMembers.Single().Reference == 201 && data.IsRelationMemberResolved(routeMaster.OrderedMembers.Single()), "12A nested route_master relation identity and relation-member linkage are retained");
        C(data.Dispositions.Any(x => x.ElementType == TransportSourceElementType.Relation && x.SourceId == 203 && x.Disposition == TransportSourceDispositionKind.SkippedByPolicy)
            && data.Dispositions.Any(x => x.ElementType == TransportSourceElementType.Relation && x.SourceId == 207 && x.Disposition == TransportSourceDispositionKind.SkippedByPolicy && x.Reason == "incomplete-critical-restriction-membership-outside-acquired-aoi")
            && !data.Relations.Any(x => x.OsmRelationId == 207),
            "12A irrelevant relations and incomplete AOI-boundary restrictions are explicitly accounted as skipped rather than entering topology");
    }

    private static void ParserFailureAndDeterminismTests()
    {
        TransportDataset normal = Parse(FixtureXml(false));
        TransportDataset reordered = Parse(FixtureXml(true));
        C(normal.ToCanonicalMetadata() == reordered.ToCanonicalMetadata(), "12A semantically irrelevant XML element ordering canonicalizes identically");
        C(normal.GetWay(100).Tags.Select(x => x.Key).SequenceEqual(normal.GetWay(100).Tags.Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal)), "12A tag bag ordering is deterministic ordinal order");

        CultureInfo old = CultureInfo.CurrentCulture;
        CultureInfo oldUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
            C(Parse(FixtureXml(false)).ToCanonicalMetadata() == normal.ToCanonicalMetadata(), "12A OSM parsing and canonical metadata are locale independent");
        }
        finally { CultureInfo.CurrentCulture = old; CultureInfo.CurrentUICulture = oldUi; }

        Throws<OsmTransportParseException>(() => Parse("<osm version=\"0.6\"><node id=\"1\" lat=\"37\" lon=\"-122\"></osm>"), ex => ex.Kind == OsmTransportParseFailureKind.InvalidXml, "12A malformed XML fails explicitly");
        Throws<OsmTransportParseException>(() => Parse("<not-osm version=\"0.6\"></not-osm>"), ex => ex.Kind == OsmTransportParseFailureKind.InvalidElement, "12A non-OSM XML root fails closed");
        Throws<OsmTransportParseException>(() => Parse("<osm version=\"0.6\"><node id=\"1\" lat=\"37\" lon=\"-122\"/><way id=\"9\"><nd ref=\"1\"/><nd ref=\"999\"/><tag k=\"highway\" v=\"residential\"/></way></osm>"), ex => ex.Kind == OsmTransportParseFailureKind.DanglingReference, "12A missing referenced node fails explicitly");
        Throws<OsmTransportParseException>(() => Parse("<osm version=\"0.6\"><node id=\"1\" lat=\"37\" lon=\"-122\"/><node id=\"1\" lat=\"38\" lon=\"-122\"/></osm>"), ex => ex.Kind == OsmTransportParseFailureKind.DuplicateSourceId, "12A conflicting duplicate source ID fails closed");
        Throws<OsmTransportParseException>(() => Parse("<osm version=\"0.6\"><relation id=\"1\"><member type=\"area\" ref=\"2\" role=\"x\"/><tag k=\"type\" v=\"route\"/></relation></osm>"), ex => ex.Kind == OsmTransportParseFailureKind.UnsupportedMemberType, "12A unsupported relation member type fails explicitly");
        using (CancellationTokenSource cts = new CancellationTokenSource())
        {
            cts.Cancel();
            Throws<OperationCanceledException>(() =>
            {
                using (MemoryStream stream = new MemoryStream(Encoding.UTF8.GetBytes(FixtureXml(false)), false))
                    new OsmXmlTransportParser().Parse(stream, cts.Token);
            }, _ => true, "12A parser cancellation aborts explicitly");
        }
    }

    private static void ProviderPlanningTests()
    {
        OpenStreetMapTransportProvider provider = new OpenStreetMapTransportProvider();
        C(provider.Descriptor.Supports(WorldEngine.Core.Providers.Core.ProviderLayerKind.Transportation) && provider.Descriptor.ProviderId.Value == "openstreetmap", "12A OSM provider registers stable transportation capability");
        C(provider.Descriptor.CredentialRequirement.Required == false && provider.Descriptor.License.LicenseClass == LicenseClass.ShareAlike && provider.Descriptor.License.Identifier == "ODbL-1.0", "12A OSM provider records no-credential ODbL attribution contract");
        ProviderRegistry registry = new ProviderRegistry(); registry.Register(provider.Descriptor);
        C(registry.Discover(WorldEngine.Core.Providers.Core.ProviderLayerKind.Transportation).Single().ProviderId.Value == "openstreetmap", "12A existing ProviderRegistry discovers OSM transportation provider");

        MapCoordinateContext sf = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(37.7749, -122.4194), 14336);
        ProviderRankResult ranked = new ProviderRanker(new ProviderHealthMonitor(new FixedClock())).Rank(
            registry.Discover(WorldEngine.Core.Providers.Core.ProviderLayerKind.Transportation),
            new ProviderRankRequest(WorldEngine.Core.Providers.Core.ProviderLayerKind.Transportation, sf.AreaOfInterest, null, new CredentialAvailabilitySnapshot(Array.Empty<CredentialReference>())));
        C(ranked.HasCandidates && ranked.RankedCandidates[0].ProviderId.Value == "openstreetmap", "12A existing ProviderRanker selects OSM as eligible primary transportation source");
        OsmTransportRequestPlan plan1 = provider.Plan(sf, "2026-08-16", "https://overpass.test/api/interpreter");
        OsmTransportRequestPlan plan2 = provider.Plan(sf, "2026-08-16", "https://backup-overpass.test/api/interpreter");
        C(plan1.Slices.Count == 1 && plan1.Slices[0].LongitudeSpanDegrees < 1d, "12A ordinary AOI produces one bounded Overpass query slice");
        C(plan1.Slices[0].Request.Identity.RequestKey == plan2.Slices[0].Request.Identity.RequestKey, "12A raw request identity is endpoint-independent and semantic-resource deterministic");
        OsmTransportRequestPlan nextEpoch = provider.Plan(sf, "2026-08-17", "https://overpass.test/api/interpreter");
        C(nextEpoch.Slices[0].Request.Identity.RequestKey != plan1.Slices[0].Request.Identity.RequestKey, "12A explicit OSM acquisition epoch prevents indefinite stale live-data cache identity");
        C(plan1.Slices[0].Query.Contains("way[\"highway\"]", StringComparison.Ordinal)
            && plan1.Slices[0].Query.Contains("rel(bw.transportWays)[\"type\"=\"restriction\"]", StringComparison.Ordinal)
            && plan1.Slices[0].Query.Contains(".restrictionRelations >;", StringComparison.Ordinal)
            && plan1.Slices[0].Query.Contains("rel(bw.transportWays)[\"type\"=\"route\"]", StringComparison.Ordinal),
            "12A deterministic Overpass query requests local roads rail paths complete restriction members and bounded route metadata");
        C(plan1.Slices[0].Query.Contains(".transportWays >;", StringComparison.Ordinal) && !plan1.Slices[0].Query.Contains(".transportRelations >;", StringComparison.Ordinal), "12A Overpass relation acquisition preserves memberships without recursively downloading remote route geometry");
        C(!plan1.Slices[0].Request.Identity.CanonicalMetadata.Contains("token", StringComparison.OrdinalIgnoreCase) && !plan1.Slices[0].Query.Contains("token", StringComparison.OrdinalIgnoreCase), "12A OSM request identity/query contain no credential material");

        MapCoordinateContext anti = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(0.1, 179.99), 50000);
        OsmTransportRequestPlan antiPlan = provider.Plan(anti, "2026-08-16", "https://overpass.test/api/interpreter");
        C(antiPlan.Slices.Count == 2 && antiPlan.Slices.All(x => x.LongitudeSpanDegrees > 0d && x.LongitudeSpanDegrees < 5d), "12A antimeridian AOI splits into two bounded non-global Overpass slices");
        C(antiPlan.Slices[0].WestDegrees == -180d || antiPlan.Slices[1].EastDegrees == 180d, "12A antimeridian query representation covers both longitude sides without a near-global rectangle");

        CultureInfo old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
            C(provider.Plan(sf, "2026-08-16", "https://overpass.test/api/interpreter").Slices[0].Request.Identity.RequestKey == plan1.Slices[0].Request.Identity.RequestKey, "12A OSM provider request identity is locale independent");
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    private static async Task ProviderAcquisitionTests()
    {
        string root = Temp("12A-provider");
        try
        {
            OpenStreetMapTransportProvider provider = new OpenStreetMapTransportProvider();
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(37.7749, -122.4194), 14336);
            OsmTransportRequestPlan plan = provider.Plan(context, "2026-08-16", "https://overpass.test/api/interpreter");
            CapturingHandler handler = new CapturingHandler(FixtureXml(false));
            using (HttpClient http = new HttpClient(handler))
            using (DownloadManager downloads = new DownloadManager(http, new ContentAddressedCache(root), new InMemoryCredentialStore(), new ProviderHealthMonitor(new FixedClock()), new FixedClock(), new ImmediateDelay()))
            {
                OsmTransportAcquirer acquirer = new OsmTransportAcquirer(downloads);
                OsmTransportAcquisitionResult first = await acquirer.AcquireAsync(plan, CancellationToken.None);
                C(first.Dataset.GetWay(100).Semantics.Name == "Main Street" && first.TransportAttempts == 1 && first.CacheHits == 0 && first.CacheMisses == 1, "12A fake-network OSM acquisition parses canonical transport through existing DownloadManager");
                string decodedBody = handler.LastBody != null && handler.LastBody.StartsWith("data=", StringComparison.Ordinal) ? Uri.UnescapeDataString(handler.LastBody.Substring(5)) : string.Empty;
                C(handler.Count == 1 && decodedBody == plan.Slices[0].Query && decodedBody.Contains("way[\"highway\"]", StringComparison.Ordinal), "12A OSM transport request is deterministic POST form data without live endpoint dependency");
                C(first.Provenance.Count == 1 && first.Provenance[0].License.Identifier == "ODbL-1.0" && first.Provenance[0].ProviderId == "openstreetmap", "12A acquisition emits OSM provenance and attribution linkage");
                OsmTransportAcquisitionResult second = await acquirer.AcquireAsync(plan, CancellationToken.None);
                C(second.CacheHits == 1 && second.TransportAttempts == 0 && handler.Count == 1, "12A complete raw cache repeat performs zero external transport");
                C(second.Dataset.ToCanonicalMetadata() == first.Dataset.ToCanonicalMetadata(), "12A cached OSM acquisition reconstructs byte-equivalent canonical transport semantics");
            }

            CapturingHandler cancelledHandler = new CapturingHandler(FixtureXml(false));
            using (HttpClient http = new HttpClient(cancelledHandler))
            using (DownloadManager downloads = new DownloadManager(http, new ContentAddressedCache(Path.Combine(root, "cancel")), new InMemoryCredentialStore(), new ProviderHealthMonitor(new FixedClock()), new FixedClock(), new ImmediateDelay()))
            {
                using (CancellationTokenSource cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await ThrowsAsync<OperationCanceledException>(() => new OsmTransportAcquirer(downloads).AcquireAsync(plan, cts.Token), _ => true, "12A cancelled OSM acquisition stops before transport mutation");
                    C(cancelledHandler.Count == 0, "12A pre-cancelled provider acquisition issues zero HTTP requests");
                }
            }
        }
        finally { Del(root); }
    }


    private static TransportDataset Parse(string xml)
    {
        using (MemoryStream stream = new MemoryStream(Encoding.UTF8.GetBytes(xml), false))
            return new OsmXmlTransportParser().Parse(stream, CancellationToken.None);
    }

    private static string FixtureXml(bool reordered)
    {
        List<string> nodes = new List<string>
        {
            Node(1,37.0000,-122.0000), Node(2,37.0000,-121.9995), Node(3,37.0010,-121.9990,"<tag k=\"highway\" v=\"crossing\"/>"), Node(4,37.0020,-121.9990), Node(5,37.0010,-122.0010), Node(6,37.0010,-121.9980),
            Node(7,37.0030,-122.0020), Node(8,37.0040,-122.0020), Node(9,37.0030,-122.0020), Node(10,37.0040,-122.0020),
            Node(11,37.0050,-122.0030), Node(12,37.0050,-121.9970), Node(13,37.0020,-122.0000), Node(14,37.0080,-122.0000),
            Node(15,37.0050,-122.0030), Node(16,37.0050,-121.9970), Node(17,37.0060,-122.0030), Node(18,37.0060,-121.9970),
            Node(19,37.0090,-122.0010), Node(20,37.0090,-121.9990), Node(21,37.0100,-122.0010), Node(22,37.0110,-121.9990),
            Node(23,37.0120,-122.0010), Node(24,37.0125,-121.9990), Node(25,37.0130,-122.0010), Node(26,37.0135,-121.9990),
            Node(27,37.0140,-122.0010), Node(28,37.0145,-121.9990), Node(29,37.0150,-122.0010), Node(30,37.0155,-121.9990),
            Node(31,37.0160,-122.0010), Node(32,37.0165,-121.9990), Node(33,37.0170,-122.0010), Node(34,37.0175,-121.9990)
        };
        List<string> ways = new List<string>
        {
            Way(100,new[]{1L,3L,4L},"<tag k=\"highway\" v=\"residential\"/><tag k=\"name\" v=\"Main Street\"/><tag k=\"official_name\" v=\"Main Street Official\"/><tag k=\"alt_name\" v=\"Old Main\"/><tag k=\"ref\" v=\"CR 7\"/><tag k=\"lanes\" v=\"2\"/><tag k=\"maxspeed\" v=\"30 mph\"/><tag k=\"surface\" v=\"asphalt\"/><tag k=\"sidewalk\" v=\"both\"/><tag k=\"worldengine:unknown-test\" v=\"keep-me\"/>"),
            Way(101,new[]{5L,3L},"<tag k=\"highway\" v=\"primary\"/><tag k=\"oneway\" v=\"yes\"/>"),
            Way(102,new[]{3L,6L},"<tag k=\"highway\" v=\"primary\"/><tag k=\"oneway\" v=\"-1\"/>"),
            Way(103,new[]{1L,2L},"<tag k=\"highway\" v=\"trunk\"/><tag k=\"lanes\" v=\"5\"/><tag k=\"lanes:forward\" v=\"3\"/><tag k=\"lanes:backward\" v=\"1\"/><tag k=\"lanes:both_ways\" v=\"1\"/><tag k=\"width\" v=\"18.5\"/><tag k=\"shoulder\" v=\"right\"/><tag k=\"parking:lane:right\" v=\"parallel\"/><tag k=\"median\" v=\"yes\"/><tag k=\"access\" v=\"yes\"/><tag k=\"vehicle\" v=\"yes\"/><tag k=\"motor_vehicle\" v=\"designated\"/>"),
            Way(104,new[]{7L,8L},"<tag k=\"highway\" v=\"motorway\"/><tag k=\"oneway\" v=\"yes\"/>"),
            Way(105,new[]{9L,10L},"<tag k=\"highway\" v=\"motorway\"/><tag k=\"oneway\" v=\"yes\"/>"),
            Way(106,new[]{11L,12L},"<tag k=\"highway\" v=\"primary\"/><tag k=\"bridge\" v=\"viaduct\"/><tag k=\"layer\" v=\"1\"/>"),
            Way(107,new[]{13L,14L},"<tag k=\"highway\" v=\"secondary\"/><tag k=\"oneway\" v=\"no\"/><tag k=\"layer\" v=\"0\"/>"),
            Way(108,new[]{15L,16L},"<tag k=\"highway\" v=\"tertiary\"/><tag k=\"tunnel\" v=\"yes\"/><tag k=\"layer\" v=\"-1\"/>"),
            Way(109,new[]{17L,18L},"<tag k=\"highway\" v=\"secondary\"/><tag k=\"layer\" v=\"2\"/><tag k=\"level\" v=\"3\"/><tag k=\"covered\" v=\"yes\"/><tag k=\"ford\" v=\"no\"/>"),
            Way(110,new[]{19L,20L,19L},"<tag k=\"highway\" v=\"tertiary\"/><tag k=\"junction\" v=\"roundabout\"/>"),
            Way(111,new[]{21L,22L},"<tag k=\"highway\" v=\"motorway_link\"/>"),
            Way(112,new[]{23L,24L},"<tag k=\"highway\" v=\"service\"/><tag k=\"service\" v=\"driveway\"/>"),
            Way(113,new[]{25L,26L},"<tag k=\"highway\" v=\"cycleway\"/><tag k=\"cycleway\" v=\"lane\"/><tag k=\"cycleway:left\" v=\"lane\"/><tag k=\"cycleway:right\" v=\"track\"/><tag k=\"cycleway:both\" v=\"shared_lane\"/>"),
            Way(114,new[]{27L,28L},"<tag k=\"highway\" v=\"footway\"/><tag k=\"foot\" v=\"designated\"/>"),
            Way(115,new[]{29L,30L},"<tag k=\"railway\" v=\"rail\"/>"),
            Way(116,new[]{31L,32L},"<tag k=\"railway\" v=\"tram\"/>"),
            Way(117,new[]{33L,34L},"<tag k=\"building\" v=\"yes\"/>"),
            Way(118,new[]{33L,34L},"<tag k=\"disused:railway\" v=\"rail\"/><tag k=\"railway\" v=\"disused\"/>"),
            Way(119,new[]{33L,34L,33L},"<tag k=\"railway\" v=\"platform\"/><tag k=\"public_transport\" v=\"platform\"/><tag k=\"area\" v=\"yes\"/>")
        };
        List<string> relations = new List<string>
        {
            Relation(200,"<member type=\"way\" ref=\"100\" role=\"from\"/><member type=\"node\" ref=\"3\" role=\"via\"/><member type=\"way\" ref=\"101\" role=\"to\"/><tag k=\"type\" v=\"restriction\"/><tag k=\"restriction\" v=\"no_left_turn\"/>"),
            Relation(201,"<member type=\"way\" ref=\"100\" role=\"\"/><member type=\"way\" ref=\"103\" role=\"\"/><tag k=\"type\" v=\"route\"/><tag k=\"route\" v=\"road\"/><tag k=\"name\" v=\"US Route 50\"/><tag k=\"ref\" v=\"US 50\"/>"),
            Relation(202,"<member type=\"way\" ref=\"116\" role=\"\"/><tag k=\"type\" v=\"route\"/><tag k=\"route\" v=\"tram\"/>"),
            Relation(203,"<member type=\"way\" ref=\"117\" role=\"outer\"/><tag k=\"type\" v=\"multipolygon\"/><tag k=\"building\" v=\"yes\"/>"),
            Relation(204,"<member type=\"way\" ref=\"100\" role=\"\"/><member type=\"way\" ref=\"99999\" role=\"\"/><tag k=\"type\" v=\"route\"/><tag k=\"route\" v=\"bus\"/><tag k=\"ref\" v=\"BUS X\"/>"),
            Relation(205,"<member type=\"relation\" ref=\"201\" role=\"\"/><tag k=\"type\" v=\"route_master\"/><tag k=\"route_master\" v=\"road\"/><tag k=\"ref\" v=\"RM 50\"/>"),
            Relation(206,"<member type=\"way\" ref=\"118\" role=\"\"/><tag k=\"type\" v=\"route\"/><tag k=\"route\" v=\"train\"/>"),
            Relation(207,"<member type=\"way\" ref=\"100\" role=\"from\"/><member type=\"node\" ref=\"3\" role=\"via\"/><member type=\"way\" ref=\"99998\" role=\"to\"/><tag k=\"type\" v=\"restriction\"/><tag k=\"restriction\" v=\"no_left_turn\"/>")
        };
        IEnumerable<string> body = reordered ? relations.Concat(ways.AsEnumerable().Reverse()).Concat(nodes.AsEnumerable().Reverse()) : nodes.Concat(ways).Concat(relations);
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?><osm version=\"0.6\" generator=\"WorldEngine-12A-fixture\">" + string.Concat(body) + "</osm>";
    }

    private static string Node(long id, double lat, double lon, string inner = "") => "<node id=\"" + id.ToString(CultureInfo.InvariantCulture) + "\" lat=\"" + lat.ToString("R", CultureInfo.InvariantCulture) + "\" lon=\"" + lon.ToString("R", CultureInfo.InvariantCulture) + "\">" + inner + "</node>";
    private static string Way(long id, IEnumerable<long> refs, string tags) => "<way id=\"" + id.ToString(CultureInfo.InvariantCulture) + "\">" + string.Concat(refs.Select(x => "<nd ref=\"" + x.ToString(CultureInfo.InvariantCulture) + "\"/>")) + tags + "</way>";
    private static string Relation(long id, string inner) => "<relation id=\"" + id.ToString(CultureInfo.InvariantCulture) + "\">" + inner + "</relation>";

    private static SourceProvenanceRecord Source()
    {
        LicenseDescriptor license = new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright", "© OpenStreetMap contributors");
        return new SourceProvenanceRecord("openstreetmap", "osm-transport", OpenStreetMapTransportProvider.DatasetVersion, "overpass-bbox/test", new string('1', 64), new string('A', 64), license, OpenStreetMapTransportProvider.QueryContractVersion);
    }




    private static byte[] ReadAll(Stream stream)
    {
        using (MemoryStream memory = new MemoryStream()) { stream.CopyTo(memory); return memory.ToArray(); }
    }


    private static string Temp(string label) { string path = Path.Combine(Path.GetTempPath(), "WorldEngine-" + label + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static void Del(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { } }

    private static void C(bool ok, string name) { _total++; if (!ok) throw new InvalidOperationException("FAIL  " + name); _passed++; Console.WriteLine("PASS  " + name); }
    private static void Throws<T>(Action action, Func<T, bool> predicate, string name) where T : Exception
    {
        _total++;
        try { action(); }
        catch (T ex) { if (!predicate(ex)) throw new InvalidOperationException("FAIL  " + name + " (wrong exception detail)", ex); _passed++; Console.WriteLine("PASS  " + name); return; }
        throw new InvalidOperationException("FAIL  " + name + " (no exception)");
    }
    private static async Task ThrowsAsync<T>(Func<Task> action, Func<T, bool> predicate, string name) where T : Exception
    {
        _total++;
        try { await action(); }
        catch (T ex) { if (!predicate(ex)) throw new InvalidOperationException("FAIL  " + name + " (wrong exception detail)", ex); _passed++; Console.WriteLine("PASS  " + name); return; }
        throw new InvalidOperationException("FAIL  " + name + " (no exception)");
    }

    private sealed class FixedClock : IClock { public DateTimeOffset UtcNow => FixedCreated; }
    private sealed class ImmediateDelay : IDelayScheduler { public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; } }
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _body; private int _count;
        public CapturingHandler(string body) { _body = body; }
        public int Count => Volatile.Read(ref _count);
        public string? LastBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(_body)) };
        }
    }
    private sealed class OwnedMemoryStream : MemoryStream
    {
        private readonly string _root;
        public OwnedMemoryStream(byte[] bytes, string root) : base(bytes, false) { _root = root; }
        protected override void Dispose(bool disposing) { base.Dispose(disposing); Del(_root); }
    }
}
}
