using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Outside connections Layer (#60), through the plan seam: motorways, trunk and primary
    /// roads and main railway lines that leave the map end on the border the way the game's road
    /// tool ends them there (the game then gives that node an outside connection); every other road
    /// ends just inside the edge as without the Layer; the connections are listed in the plan and
    /// counted in the Import report.
    /// </summary>
    internal static class OutsideConnectionsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await APrimaryLeavingTheMapEndsOnTheBorder();
            checks += await ARaisedRoadLeavingTheMapEndsOnTheTerrainBound();
            checks += await MotorwayCarriagewaysKeepTheirDirections();
            checks += await CarriagewaysCloseTogetherLeaveTheMapApart();
            checks += await OneWayRoadsWithoutAConnectionDoNotLeadNowhere();
            checks += await AMainLineGetsATrainConnection();
            checks += await ATrackBesideADoubleTrackGetsNoConnectionOfItsOwn();
            checks += await OnlyMainRoadsAndLinesConnect(TestPlaces.Davis);
            checks += await OnlyMainRoadsAndLinesConnect(TestPlaces.SanFrancisco);
            checks += await OnlyMainRoadsAndLinesConnect(TestPlaces.Innsbruck);
            checks += await OnlyMainRoadsAndLinesConnect(TestPlaces.Amsterdam);
            checks += await WithNoMainRoadLesserRoadsConnect();
            checks += await APlaceWithNoMainRoadStillGetsARoadConnection(TestPlaces.Yosemite, "Southside Drive", "Northside Drive");
            Console.WriteLine("Outside connections tests: PASS (" + checks + " checks)");
            return checks;
        }

        // The synthetic map is 2000 m; the game's terrain bounds lie half a heightmap cell (of 4096) inside it.
        private const double MapSize = 2000d;
        private static double Bound => MapSize / 2 - MapSize / 4096 / 2;

        private static double Width(RoadCatalogue catalogue, string prefab) =>
            catalogue.Types.Where(t => t.PrefabId == prefab).Select(t => t.WidthMeters)
                .Concat(catalogue.Tracks.Where(t => t.PrefabId == prefab).Select(t => t.WidthMeters)).First();

        /// <summary>
        /// A primary road runs from the centre 1400 m east, over the 1000 m edge; a secondary road
        /// does the same to the north. With the Layer the primary ends on the east border, its node
        /// half its width beyond the game's terrain bound (where the road tool puts it), and is listed
        /// and reported as a connection; the secondary road is cut inside the edge as before and not listed.
        /// </summary>
        private static async Task<int> APrimaryLeavingTheMapEndsOnTheBorder()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, 0).Node(2, 1400, 0).Node(3, 0, 1400)
                .Way(10, "primary", 1, 2)
                .Way(20, "secondary", 1, 3);
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult result = await osm.PlanAllAsync(catalogue, Layer.OutsideConnections);
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("roads not planned");
            OutsideConnectionsPlan connections = result.Plan.OutsideConnections ?? throw new Exception("outside connections not planned");

            RoadSubmission[] primary = roads.Submissions.Where(s => s.SourceId == "osm:way:10").ToArray();
            double w = Width(catalogue, primary[0].PrefabId);
            double reach = primary.Max(s => Math.Max(s.Start.X, s.End.X));
            Check(Math.Abs(reach - (Bound + w / 2)) < 0.01, "the primary ends half its width beyond the terrain bound: " + reach.ToString("0.000") + " vs " + (Bound + w / 2).ToString("0.000"));
            Check(connections.Connections.Count == 1, "one connection: " + string.Join(", ", connections.Connections.Select(c => c.Feature)));
            PlannedOutsideConnection c = connections.Connections[0];
            Check(c.SourceId == "osm:way:10" && c.Kind == OutsideConnectionKind.Road && c.Border == MapBorder.East && c.Direction == OutsideConnectionDirection.Both,
                "the primary's connection on the east border, both ways: " + c.SourceId + " " + c.Kind + " " + c.Border + " " + c.Direction);
            Check(primary.Any(s => s.EndEndpoint == c.Endpoint || s.StartEndpoint == c.Endpoint) && Math.Abs(c.Position.X - reach) < 1e-9, "the connection is the primary's border end");

            RoadSubmission[] street = roads.Submissions.Where(s => s.SourceId == "osm:way:20").ToArray();
            double streetReach = street.Max(s => Math.Max(s.Start.Z, s.End.Z));
            Check(streetReach < MapSize / 2 - 2, "the secondary road still ends inside the edge: " + streetReach.ToString("0.0"));

            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.OutsideConnections);
            Check(report.Entries.Count(e => e.Outcome != Outcome.Skipped) == 1 && report.Entries.Single(e => e.Outcome != Outcome.Skipped).Feature.Contains("osm:way:10"),
                "the report counts the one connection: " + string.Join("; ", report.Entries.Select(e => e.Outcome + " " + e.Feature + " " + e.Reason)));
            ReportEntry roadEntry = result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature.StartsWith("road osm:way:10 ", StringComparison.Ordinal));
            Check(!roadEntry.Reason.Contains(RoadsReport.MapEdgeReason), "the primary is not reported cut at the edge: " + roadEntry.Outcome + " " + roadEntry.Reason);

            // The Mod reads the node back: one the game did not make is reported skipped with its reason, and counted.
            ImportReport after = result.Report.WithOutsideConnectionsChecked(connections, new Dictionary<PlannedOutsideConnection, string> { [c] = "the game made no outside connection there" });
            LayerReport checkedReport = after.Layers.Single(l => l.Layer == Layer.OutsideConnections);
            Check(checkedReport.Entries.Single(e => e.Feature == c.ReportFeature).Outcome == Outcome.Skipped
                && checkedReport.Notes.Any(n => n.Contains("made 0 of the 1")), "a connection the game did not make is reported skipped: " + string.Join("; ", checkedReport.Notes));
            return 8;
        }

        /// <summary>
        /// Ticket #85 (SF's way 48191417): a primary bridge leaves the map raised, over a street 20 m
        /// inside the edge. Its border end stays raised, at its own level, and stops on the terrain
        /// bound itself, not half its width beyond it, so it lies within the map; it is still
        /// listed as a connection.
        /// </summary>
        private static async Task<int> ARaisedRoadLeavingTheMapEndsOnTheTerrainBound()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, 0).Node(2, 800, 0).Node(3, 1400, 0).Node(4, 980, -300).Node(5, 980, 300)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 2, 3)
                .Way(20, "secondary", 4, 5);
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult result = await osm.PlanAllAsync(catalogue, Layer.OutsideConnections);
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("roads not planned");
            OutsideConnectionsPlan connections = result.Plan.OutsideConnections ?? throw new Exception("outside connections not planned");
            RoadSubmission[] bridge = roads.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            RoadSubmission last = bridge.OrderByDescending(s => Math.Max(s.Start.X, s.End.X)).First();
            double reach = Math.Max(last.Start.X, last.End.X);
            double elevation = last.End.X > last.Start.X ? last.EndElevationMetres : last.StartElevationMetres;
            Check(elevation > 0.5 && last.Level > 0, "the bridge leaves the map raised: " + elevation.ToString("0.0") + " m");
            Check(Math.Abs(reach - Bound) < 0.01 && reach <= MapSize / 2, "its raised end stops on the terrain bound, inside the map: " + reach.ToString("0.000") + " vs " + Bound.ToString("0.000"));
            Check(connections.Connections.Any(c => c.SourceId == "osm:way:11"), "it is listed as a connection: " + string.Join(", ", connections.Connections.Select(c => c.Feature)));
            return 3;
        }

        /// <summary>
        /// Public issue 13 (Istanbul): only main roads get an outside connection, so a lesser one-way road cut at the
        /// edge led nowhere. The two carriageways of one road are joined just inside the edge; a single one-way street
        /// goes back to its last junction, whichever way it runs; a two-way road still ends at the edge, and a one-way
        /// road with an outside connection is left alone.
        /// </summary>
        private static async Task<int> OneWayRoadsWithoutAConnectionDoNotLeadNowhere()
        {
            (string, string)[] Tags(string highway, string? name, bool oneWay) => new[] { ("highway", highway) }
                .Concat(name == null ? Array.Empty<(string, string)>() : new[] { ("name", name) }).Concat(oneWay ? new[] { ("oneway", "yes") } : Array.Empty<(string, string)>()).ToArray();
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, -600).Node(2, 0, -300).Node(3, 0, 0).Node(4, 0, 40).Node(5, 0, 300).Node(6, 0, 600)
                .Node(11, 1400, 0).Node(12, 1400, 40).Node(13, 1400, 300).Node(14, 1400, -300).Node(15, 500, 300).Node(16, 500, 600).Node(17, 1400, 600).Node(18, -1400, -600)
                .Node(71, 600, -450).Node(72, 1400, -450)
                .Way(10, Tags("secondary", "North Street", false), 1, 2, 3, 4, 5, 6)
                .Way(20, Tags("secondary", "Ring Road", true), 3, 11)
                .Way(21, Tags("secondary", "Ring Road", true), 12, 4)
                .Way(30, Tags("tertiary", "Out Street", true), 5, 15, 13)
                .Way(31, Tags("tertiary", "Cross Street", false), 15, 16)
                .Way(40, Tags("tertiary", "In Street", true), 14, 2)
                .Way(50, Tags("tertiary", "Both Ways", false), 6, 16, 17)
                .Way(60, Tags("primary", "Main Road", true), 1, 18)
                .Way(70, Tags("tertiary", "Lone Street", true), 71, 72);
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult before, after;
            RoadsFinish.SkipOneWayEdgeEnds = true;
            try { before = await osm.PlanAllAsync(catalogue, Layer.OutsideConnections); }
            finally { RoadsFinish.SkipOneWayEdgeEnds = false; }
            after = await osm.PlanAllAsync(catalogue, Layer.OutsideConnections);
            var oneWay = new HashSet<string>(catalogue.Types.Where(t => t.OneWay).Select(t => t.PrefabId), StringComparer.Ordinal);
            int Stranded(ImportResult r) => OneWayEdgeEnds.Stranded(r.Plan.Roads!.Submissions, s => oneWay.Contains(s.PrefabId));
            RoadSubmission[] Of(ImportResult r, int way) => r.Plan.Roads!.Submissions.Where(s => s.SourceId == "osm:way:" + way).ToArray();
            double Reach(ImportResult r, int way) => Of(r, way).Select(s => Math.Max(Math.Max(s.Start.X, s.End.X), Math.Max(-s.Start.X, -s.End.X))).DefaultIfEmpty(0).Max();
            ReportEntry Entry(ImportResult r, int way) => r.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.First(e => e.Feature.StartsWith("road osm:way:" + way + " ", StringComparison.Ordinal));

            Check(Stranded(before) == 5, "without the rule five one-way ends lead nowhere: " + Stranded(before));
            Check(Stranded(after) == 0, "none is left: " + Stranded(after));
            RoadSubmission link = after.Plan.Roads!.Submissions.Single(s => s.PieceId.EndsWith(":edge-link", StringComparison.Ordinal));
            Check(Reach(after, 20) > 950 && Reach(after, 21) > 950 && Of(after, 20).Any(s => s.EndEndpoint == link.StartEndpoint && s.End.Equals(link.Start))
                && Of(after, 21).Any(s => s.StartEndpoint == link.EndEndpoint && s.Start.Equals(link.End)), "the ring road's carriageways run to the edge and are joined there");
            double half = Width(catalogue, link.PrefabId) / 2;
            Check(Math.Max(link.Start.X, link.End.X) + half < MapSize / 2, "the link lies inside the map: " + (Math.Max(link.Start.X, link.End.X) + half).ToString("0.0"));
            Check(Math.Abs(Reach(after, 30) - 500) < 1 && Entry(after, 30).Outcome == Outcome.Approximated && Entry(after, 30).Reason.Contains("only led to the map edge"),
                "the street leading out goes back to its last junction: " + Reach(after, 30).ToString("0") + " " + Entry(after, 30).Reason);
            Check(Of(after, 40).Length == 0 && Entry(after, 40).Outcome == Outcome.Skipped && Entry(after, 40).Reason.Contains("only led in from the map edge"),
                "the street leading in is left out, with its reason: " + Entry(after, 40).Outcome + " " + Entry(after, 40).Reason);
            Check(Of(after, 70).Length == 0 && Entry(after, 70).Outcome == Outcome.Skipped && Entry(after, 70).Reason.Contains("it joins no other road"),
                "a one-way street that joins no other road is left out, with its reason: " + Entry(after, 70).Outcome + " " + Entry(after, 70).Reason);
            Check(Reach(after, 50) > 950 && Entry(after, 50).Reason == Entry(before, 50).Reason, "a two-way road still ends at the edge");
            Check(after.Plan.OutsideConnections!.Connections.Single().SourceId == "osm:way:60" && Reach(after, 60) > MapSize / 2, "the one-way main road keeps its outside connection");
            return 9;
        }
        /// <summary>
        /// A motorway's two one-way carriageways leave by the east edge: the eastbound one ends on
        /// the border (traffic out), the westbound one starts there (traffic in). A motorway link
        /// crossing the edge gets no connection and ends inside it.
        /// </summary>
        private static async Task<int> MotorwayCarriagewaysKeepTheirDirections()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(11, 0, -20).Node(12, 1400, -20).Node(13, 1400, 20).Node(14, 0, 20).Node(15, 300, -400).Node(16, 1400, -400)
                .Way(30, new[] { ("highway", "motorway"), ("oneway", "yes") }, 11, 12)
                .Way(31, new[] { ("highway", "motorway"), ("oneway", "yes") }, 13, 14)
                .Way(32, new[] { ("highway", "motorway_link"), ("oneway", "no") }, 15, 16);
            ImportResult result = await osm.PlanAllAsync(RoadsLayerTests.FixtureCatalogue(), Layer.OutsideConnections);
            OutsideConnectionsPlan connections = result.Plan.OutsideConnections ?? throw new Exception("outside connections not planned");
            RoadsPlan roads = result.Plan.Roads!;
            PlannedOutsideConnection? east = connections.Connections.SingleOrDefault(c => c.SourceId == "osm:way:30");
            PlannedOutsideConnection? west = connections.Connections.SingleOrDefault(c => c.SourceId == "osm:way:31");
            Check(east != null && east.Direction == OutsideConnectionDirection.Out && roads.Submissions.Any(s => s.EndEndpoint == east.Endpoint),
                "the eastbound carriageway ends on the border, traffic out: " + east?.Direction);
            Check(west != null && west.Direction == OutsideConnectionDirection.In && roads.Submissions.Any(s => s.StartEndpoint == west.Endpoint),
                "the westbound carriageway starts on the border, traffic in: " + west?.Direction);
            Check(connections.Connections.All(c => c.SourceId != "osm:way:32"), "the link gets no connection");
            double linkReach = roads.Submissions.Where(s => s.SourceId == "osm:way:32").Max(s => Math.Max(s.Start.X, s.End.X));
            Check(linkReach < MapSize / 2 - 2, "the link ends inside the edge: " + linkReach.ToString("0.0"));
            return 4;
        }

        /// <summary>
        /// Ticket #87 (SF's Junipero Serra Boulevard, 15.3 m apart with 16 m wide carriageways, and
        /// John F Foran Freeway, ends 22 m apart with half widths of 10 and 12 m: the game made one
        /// connection of each pair): two motorway carriageways leave by the east edge closer together
        /// than their road surfaces are wide. Both keep their connection, their border ends moved
        /// apart along the border by no more than needed, so the surfaces no longer meet there.
        /// </summary>
        private static async Task<int> CarriagewaysCloseTogetherLeaveTheMapApart()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(11, 0, -5).Node(12, 1400, -5).Node(13, 1400, 5).Node(14, 0, 5)
                .Way(30, new[] { ("highway", "motorway"), ("oneway", "yes") }, 11, 12)
                .Way(31, new[] { ("highway", "motorway"), ("oneway", "yes") }, 13, 14);
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult result = await osm.PlanAllAsync(catalogue, Layer.OutsideConnections);
            OutsideConnectionsPlan connections = result.Plan.OutsideConnections ?? throw new Exception("outside connections not planned");
            PlannedOutsideConnection? east = connections.Connections.SingleOrDefault(c => c.SourceId == "osm:way:30");
            PlannedOutsideConnection? west = connections.Connections.SingleOrDefault(c => c.SourceId == "osm:way:31");
            Check(east != null && west != null, "both carriageways keep their connection: " + string.Join(", ", connections.Connections.Select(c => c.Feature)));
            double w30 = Width(catalogue, east!.PrefabId), w31 = Width(catalogue, west!.PrefabId);
            double apart = Math.Abs(east!.Position.Z - west!.Position.Z);
            Check(apart >= (w30 + w31) / 2 && apart <= (w30 + w31) / 2 + 2, "their border ends are moved just apart: " + apart.ToString("0.00") + " m for widths " + w30 + " and " + w31);
            Check(Math.Abs(east.Position.Z + west.Position.Z) < 0.01, "each moved by half: " + east.Position.Z.ToString("0.00") + " and " + west.Position.Z.ToString("0.00"));
            return 3;
        }

        /// <summary>
        /// A railway main line leaves by the west edge and a tram line by the north edge: the main
        /// line ends on the border as a train connection, the tram line ends inside the edge.
        /// </summary>
        private static async Task<int> AMainLineGetsATrainConnection()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(21, 0, 300).Node(22, -1400, 300).Node(23, 300, 0).Node(24, 300, 1400)
                .Way(40, new[] { ("railway", "rail") }, 21, 22)
                .Way(41, new[] { ("railway", "tram") }, 23, 24);
            RoadCatalogue catalogue = RailTests.FixtureCatalogue();
            ImportResult result = await osm.PlanAllAsync(catalogue, Layer.Rail, Layer.OutsideConnections);
            RailPlan rail = result.Plan.Rail ?? throw new Exception("rail not planned: " + string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries).Select(e => e.Feature + " " + e.Reason)));
            OutsideConnectionsPlan connections = result.Plan.OutsideConnections ?? throw new Exception("outside connections not planned");
            PlannedOutsideConnection? train = connections.Connections.SingleOrDefault(c => c.SourceId == "osm:way:40");
            Check(train != null && train.Kind == OutsideConnectionKind.Train && train.Border == MapBorder.West, "the main line is a train connection on the west border: " + train?.Kind + " " + train?.Border);
            RoadSubmission[] line = rail.Tracks.Submissions.Where(s => s.SourceId == "osm:way:40").ToArray();
            double w = Width(catalogue, line[0].PrefabId);
            double reach = line.Min(s => Math.Min(s.Start.X, s.End.X));
            Check(Math.Abs(reach + Bound + w / 2) < 0.01, "the track ends half its width beyond the west terrain bound: " + reach.ToString("0.000"));
            Check(connections.Connections.All(c => c.SourceId != "osm:way:41"), "the tram line gets no connection");
            double tramReach = rail.Tracks.Submissions.Where(s => s.SourceId == "osm:way:41").Max(s => Math.Max(s.Start.Z, s.End.Z));
            Check(tramReach < MapSize / 2 - 2, "the tram line ends inside the edge: " + tramReach.ToString("0.0"));
            return 4;
        }

        /// <summary>
        /// Two single tracks 4 m apart (one double track) and a third track 9 m beside them leave by
        /// the west edge (Davis, UP Martinez Subdivision). The double track is 12 m wide and the single
        /// 8 m, so their border ends would overlap and the game refuses the narrower one: only the
        /// double track gets a connection, the third track ends inside the edge and is reported left out.
        /// </summary>
        private static async Task<int> ATrackBesideADoubleTrackGetsNoConnectionOfItsOwn()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(51, 0, 300).Node(52, -1400, 300).Node(53, 0, 304).Node(54, -1400, 304).Node(55, 0, 313).Node(56, -1400, 313)
                .Way(60, new[] { ("railway", "rail") }, 51, 52)
                .Way(61, new[] { ("railway", "rail") }, 53, 54)
                .Way(62, new[] { ("railway", "rail") }, 55, 56);
            RoadCatalogue catalogue = RailTests.FixtureCatalogue();
            ImportResult result = await osm.PlanAllAsync(catalogue, Layer.Rail, Layer.OutsideConnections);
            RailPlan rail = result.Plan.Rail ?? throw new Exception("rail not planned");
            OutsideConnectionsPlan connections = result.Plan.OutsideConnections ?? throw new Exception("outside connections not planned");
            Check(connections.Connections.Count == 1 && connections.Connections[0].PrefabId == "TrackPrefab:Double Train Track",
                "one connection, the double track's: " + string.Join(", ", connections.Connections.Select(c => c.SourceId + " " + c.PrefabId + " " + c.Position)));
            double thirdReach = rail.Tracks.Submissions.Where(s => s.SourceId == "osm:way:62").Max(s => Math.Max(-s.Start.X, -s.End.X));
            Check(thirdReach < MapSize / 2 - 2, "the third track ends inside the edge: " + thirdReach.ToString("0.0"));
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.OutsideConnections);
            Check(report.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Feature.Contains("osm:way:62") && e.Reason.Contains("beside")),
                "the third track is reported left out beside the double track: " + string.Join("; ", report.Entries.Select(e => e.Outcome + " " + e.Feature + " " + e.Reason)));
            return 3;
        }

        private static readonly string[] MainHighways = { "motorway", "trunk", "primary" };

        /// <summary>
        /// On a recorded place: every connection is a motorway, trunk or primary road (no link) or a
        /// main railway line, its end lies on the border line the road tool snaps to, every other
        /// road and track ends inside the edge, and the report has one counted entry per connection.
        /// </summary>
        private static async Task<int> OnlyMainRoadsAndLinesConnect(TestPlace place, params string[] expected)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return 0;
            RoadCatalogue catalogue = RailTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Rail, Layer.OutsideConnections }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Streets,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            OutsideConnectionsPlan plan = result.Plan.OutsideConnections ?? throw new Exception(place.Name + ": outside connections not planned");
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception(place.Name + ": roads not planned");
            RoadsPlan tracks = result.Plan.Rail?.Tracks ?? throw new Exception(place.Name + ": rail not planned");
            double bound = place.MapSizeMetres / 2 - place.MapSizeMetres / 4096 / 2, half = place.MapSizeMetres / 2;

            var bad = plan.Connections.Where(c => c.Kind == OutsideConnectionKind.Road ? !MainHighways.Contains(c.SourceClass) : c.SourceClass != "rail" && c.SourceClass != "narrow_gauge" && c.SourceClass != "preserved").ToArray();
            Check(bad.Length == 0, place.Name + ": only motorway, trunk and primary roads and railway main lines connect, not " + string.Join(", ", bad.Take(3).Select(c => c.Feature + " " + c.SourceClass)));
            var off = plan.Connections.Where(c =>
            {
                double w = Width(catalogue, c.PrefabId);
                double along = c.Border == MapBorder.East || c.Border == MapBorder.West ? Math.Abs(c.Position.X) : Math.Abs(c.Position.Z);
                RoadsPlan owner = c.Kind == OutsideConnectionKind.Road ? roads : tracks;
                RoadSubmission? end = owner.Submissions.FirstOrDefault(s => s.StartEndpoint == c.Endpoint || s.EndEndpoint == c.Endpoint);
                if (end == null) return true;
                // A raised end stops on the terrain bound itself (ticket #85), any other on the road tool's line.
                bool raised = (end.StartEndpoint == c.Endpoint ? end.StartElevationMetres : end.EndElevationMetres) > 0.5;
                return Math.Abs(along - (raised ? bound : bound + w / 2)) > 0.01;
            }).ToArray();
            Check(off.Length == 0, place.Name + ": every connection is a planned end on the border line, not " + string.Join(", ", off.Take(3).Select(c => c.Feature + " " + c.Position)));
            var ends = new HashSet<string>(plan.Connections.Select(c => c.Endpoint), StringComparer.Ordinal);
            var beyond = roads.Submissions.Concat(tracks.Submissions).Where(s => !ends.Contains(s.StartEndpoint) && !ends.Contains(s.EndEndpoint))
                .Where(s => Math.Max(Math.Max(Math.Abs(s.Start.X), Math.Abs(s.Start.Z)), Math.Max(Math.Abs(s.End.X), Math.Abs(s.End.Z))) + Width(catalogue, s.PrefabId) / 2 > half).ToArray();
            Check(beyond.Length == 0, place.Name + ": every other road and track ends inside the edge, not " + string.Join(", ", beyond.Take(3).Select(s => s.Feature)));
            PlannedOutsideConnection[] trains = plan.Connections.Where(c => c.Kind == OutsideConnectionKind.Train).ToArray();
            string[] overlapping = trains.SelectMany((a, i) => trains.Skip(i + 1).Where(b => b.Border == a.Border
                && Math.Sqrt(Math.Pow(a.Position.X - b.Position.X, 2) + Math.Pow(a.Position.Z - b.Position.Z, 2)) < (Width(catalogue, a.PrefabId) + Width(catalogue, b.PrefabId)) / 2)
                .Select(b => a.Feature + " and " + b.Feature)).ToArray();
            Check(overlapping.Length == 0, place.Name + ": no two track connections overlap on the border (the game refuses one), not " + string.Join(", ", overlapping.Take(3)));
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.OutsideConnections);
            Check(report.Entries.Count(e => e.Outcome != Outcome.Skipped) == plan.Connections.Count, place.Name + ": one report entry per connection");
            foreach (string name in expected)
                Check(plan.Connections.Any(c => c.Feature.Contains(name)), place.Name + ": " + name + " leaves the map by an outside connection; connections: " + string.Join(", ", plan.Connections.Select(c => c.Feature)));

            Console.WriteLine(place.Name + ": " + plan.Connections.Count(c => c.Kind == OutsideConnectionKind.Road) + " road and " + plan.Connections.Count(c => c.Kind == OutsideConnectionKind.Train)
                + " railway outside connections (" + report.Entries.Count(e => e.Outcome == Outcome.Approximated) + " carried on to the border, " + report.Entries.Count(e => e.Outcome == Outcome.Skipped) + " candidates left out): "
                + string.Join("; ", plan.Connections.Select(c => c.Feature.Replace("road ", string.Empty).Replace("railway ", string.Empty) + " " + c.Border + " " + c.Direction)));
            foreach (var g in report.Entries.Where(e => e.Outcome == Outcome.Skipped).GroupBy(e => e.Reason.Split(':', ';')[1].Trim().Split(' ').Take(5).Aggregate((a, b) => a + " " + b)))
                Console.WriteLine("  left out, " + g.Key + "... (" + g.Count() + "): " + string.Join(", ", g.Select(e => e.Feature.Replace("outside connection road ", string.Empty).Replace("outside connection railway ", string.Empty))));
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 5 + expected.Length);
        }

        /// <summary>
        /// Ticket 186 (Yosemite: Southside Drive, Northside Drive, Tioga Road and Glacier Point Road
        /// were cut at the edge, the map had no outside road connection and the game would not list
        /// it as playable). With no motorway, trunk or primary road leaving the map, the secondary
        /// and tertiary roads that leave it connect; a residential road does only when those are
        /// missing too; a service road never does.
        /// </summary>
        private static async Task<int> WithNoMainRoadLesserRoadsConnect()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, 0).Node(2, 1400, 0).Node(3, 0, 1400).Node(4, 0, -1400).Node(5, -1400, 0)
                .Way(10, "secondary", 1, 2)
                .Way(20, "tertiary", 1, 3)
                .Way(30, "residential", 1, 4)
                .Way(40, "service", 1, 5);
            ImportResult result = await osm.PlanAllAsync(catalogue, Layer.OutsideConnections);
            OutsideConnectionsPlan connections = result.Plan.OutsideConnections ?? throw new Exception("outside connections not planned");
            string[] sources = connections.Connections.Select(c => c.SourceId).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Check(sources.SequenceEqual(new[] { "osm:way:10", "osm:way:20" }), "the secondary and the tertiary road connect, nothing else: " + string.Join(", ", sources));
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.OutsideConnections);
            Check(report.Notes.Any(n => n.Contains("no motorway, trunk or primary road leaves the map")), "the report says why lesser roads connect: " + string.Join("; ", report.Notes));

            var streets = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, 0).Node(4, 0, -1400).Node(5, -1400, 0)
                .Way(30, "residential", 1, 4)
                .Way(40, "service", 1, 5);
            ImportResult streetsResult = await streets.PlanLayersAsync(DetailLevel.Everything, Layer.Roads, Layer.OutsideConnections);
            OutsideConnectionsPlan local = streetsResult.Plan.OutsideConnections ?? throw new Exception("outside connections not planned");
            Check(local.Connections.Count == 1 && local.Connections[0].SourceId == "osm:way:30", "with nothing better the residential road connects, the service road does not: "
                + string.Join(", ", local.Connections.Select(c => c.SourceId)) + " | " + string.Join("; ", streetsResult.Report.Layers.Where(l => l.Layer == Layer.Roads || l.Layer == Layer.OutsideConnections)
                    .SelectMany(l => l.Entries).Select(e => e.Outcome + " " + e.Feature + ": " + e.Reason)));
            return 3;
        }

        private static async Task<int> APlaceWithNoMainRoadStillGetsARoadConnection(TestPlace place, params string[] expected)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.OutsideConnections }, place.MapSizeMetres)
            {
                RoadCatalogue = RailTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Everything,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            OutsideConnectionsPlan plan = result.Plan.OutsideConnections ?? throw new Exception(place.Name + ": outside connections not planned");
            PlannedOutsideConnection[] roads = plan.Connections.Where(c => c.Kind == OutsideConnectionKind.Road).ToArray();
            Check(roads.Length > 0, place.Name + ": the map has an outside road connection (the game requires one to list the map)");
            Check(roads.All(c => c.SourceClass == "secondary" || c.SourceClass == "tertiary"), place.Name + ": its connections are secondary and tertiary roads: "
                + string.Join(", ", roads.Select(c => c.Feature + " " + c.SourceClass)));
            foreach (string name in expected)
                Check(roads.Any(c => c.Feature.Contains(name)), place.Name + ": " + name + " leaves the map by an outside connection; connections: " + string.Join(", ", roads.Select(c => c.Feature)));
            Console.WriteLine(place.Name + ": " + roads.Length + " road outside connections with no main road at the edge: " + string.Join("; ", roads.Select(c => c.Feature.Replace("road ", string.Empty) + " " + c.Border)));
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 2 + expected.Length);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Outside connections check failed: " + what);
        }
    }
}
