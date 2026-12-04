using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Paths Layer (ticket #54) through the plan seam: footpaths, cycle paths, shared paths,
    /// pedestrian streets and steps, planned after the roads and joined to them where they meet.
    /// </summary>
    internal static class PathsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += PathTypesAreChosenByWhatTheyCarry();
            checks += await PathsJoinTheRoadsTheyMeet();
            checks += await PathsCrossTracksAtGrade();
            checks += await ARailwayAlsoMappedAsAFootwayIsBuiltAsTheRailway();
            checks += await WalkersGetFootpathsAndSharedPaths();
            checks += await PathsBesideARoadAreItsSidewalk();
            checks += await PathsFollowTheDetailLevel();
            checks += await PathBridgesAndTunnelsAreGradeSeparated();
            checks += PathsFollowTheTerrain();
            checks += await PathBridgesAndTunnelsInRecordedPlaces(TestPlaces.Davis, DetailLevel.Streets);
            checks += await PathBridgesAndTunnelsInRecordedPlaces(TestPlaces.Monaco, DetailLevel.Everything);
            checks += await TreesKeepClearOfPaths();
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam }) checks += await EveryPathIsReportedAndJoined(place);
            checks += await PathsKeepClearOfRoadOutlines(TestPlaces.Davis, DetailLevel.Streets);
            checks += await PathsKeepClearOfRoadOutlines(TestPlaces.SanFrancisco, DetailLevel.Everything);
            checks += await PathsKeepClearOfRoadOutlines(TestPlaces.Monaco, DetailLevel.Everything);
            checks += await PathsKeepClearOfRoadOutlines(TestPlaces.Amsterdam, DetailLevel.Streets);
            Console.WriteLine("Paths Layer tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int PathTypesAreChosenByWhatTheyCarry()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            PathTypeChoice foot = PathTypes.Choose(catalogue.Paths, PathKind.Foot, false)!;
            PathTypeChoice cycle = PathTypes.Choose(catalogue.Paths, PathKind.Cycle, false)!;
            PathTypeChoice oneWay = PathTypes.Choose(catalogue.Paths, PathKind.Cycle, true)!;
            PathTypeChoice shared = PathTypes.Choose(catalogue.Paths, PathKind.Shared, false)!;
            Check(foot.Type.PedestrianLanes > 0 && foot.Type.BikeForwardLanes == 0 && foot.Type.WidthMeters < 5 && foot.Approximation.Length == 0, "a footway gets a narrow walking-only path: " + foot.Type);
            Check(cycle.Type.PedestrianLanes == 0 && cycle.Type.BikeForwardLanes > 0 && cycle.Type.BikeBackwardLanes > 0, "a two-way cycleway gets a two-way cycle path: " + cycle.Type);
            Check(oneWay.Type.BikeForwardLanes > 0 && oneWay.Type.BikeBackwardLanes == 0, "a one-way cycleway gets a one-way cycle path: " + oneWay.Type);
            Check(shared.Type.PedestrianLanes > 0 && shared.Type.BikeForwardLanes > 0 && shared.Type.BikeBackwardLanes > 0, "a shared path carries both: " + shared.Type);
            // Without a two-way cycle path, a two-way cycleway is approximated, never silently one-way.
            PathTypeChoice substitute = PathTypes.Choose(catalogue.Paths.Where(t => t != cycle.Type && t != shared.Type).ToList(), PathKind.Cycle, false)!;
            Check(substitute.Approximation.Length > 0, "a substitute type carries a reason: " + substitute.Type);
            Check(PathTypes.Choose(Array.Empty<PathType>(), PathKind.Foot, false) == null, "no path types, no choice");
            return 6;
        }

        /// <summary>
        /// A street with a footway crossing it at a mapped node in its middle, a cycleway leaving its
        /// end, and a sidewalk drawn beside it: the footway is cut where it crosses and both halves end
        /// on the street, the cycleway shares the street's end, the sidewalk is left out and counted,
        /// and the street itself is planned exactly as without paths.
        /// </summary>
        private static async Task<int> PathsJoinTheRoadsTheyMeet()
        {
            RoadsCleanupTests.SyntheticOsm Osm() => new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0)
                .Node(20, 0, -150).Node(21, 0, 150)
                .Node(30, -300, 6).Node(31, 300, 6)
                .Node(41, 300, -200)
                .Way(1, new[] { ("highway", "residential"), ("name", "Main Street") }, 1, 2, 3)
                .Way(10, new[] { ("highway", "footway"), ("name", "Park Walk") }, 20, 2, 21)
                .Way(30, new[] { ("highway", "footway"), ("footway", "sidewalk") }, 30, 31)
                .Way(40, new[] { ("highway", "cycleway") }, 3, 41);
            ImportResult without = await Osm().PlanLayersAsync(DetailLevel.Streets, Layer.Roads);
            ImportResult result = await Osm().PlanLayersAsync(DetailLevel.Streets, Layer.Roads, Layer.Paths);
            RoadsPlan roads = result.Plan.Roads!;
            PathsPlan paths = result.Plan.Paths ?? throw new Exception("paths were not planned: " + Reasons(result));
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Paths);

            Check(roads.Submissions.Count == without.Plan.Roads!.Submissions.Count
                && roads.Submissions.Zip(without.Plan.Roads.Submissions, (a, b) => a.Start.X == b.Start.X && a.End.X == b.End.X && a.StartEndpoint == b.StartEndpoint).All(x => x),
                "the street is planned exactly as without paths");
            ReportEntry walk = Entry(report, "osm:way:10"), cycle = Entry(report, "osm:way:40");
            Check(walk.Outcome != Outcome.Skipped && cycle.Outcome != Outcome.Skipped, "the footway and the cycleway are built: " + walk.Outcome + " " + walk.Reason + " / " + cycle.Outcome + " " + cycle.Reason);
            Check(report.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Feature.IndexOf("sidewalk", StringComparison.OrdinalIgnoreCase) >= 0 && e.Count == 1),
                "the sidewalk is left out and counted: " + string.Join("; ", report.Entries.Select(e => e.Feature + " " + e.Count)));
            Check(!paths.Network.Submissions.Any(s => s.SourceId == "osm:way:30"), "nothing of the sidewalk is planned");

            RoadSubmission[] footway = paths.Network.Submissions.Where(s => s.SourceId == "osm:way:10").ToArray();
            string[] shared = footway.Select(s => s.StartEndpoint).Concat(footway.Select(s => s.EndEndpoint)).GroupBy(e => e).Where(g => g.Count() == 2).Select(g => g.Key).ToArray();
            Check(footway.Length == 2 && shared.Length == 1, "the footway is cut in two where it crosses the street: " + string.Join(", ", footway.Select(s => s.ToString())));
            PathAttachment crossing = paths.Attachments.Single(a => a.Endpoint == shared[0]);
            Check(Math.Abs(crossing.Position.Z) < 0.01 && Math.Abs(crossing.Position.X) < 0.5 && crossing.RoadFeature.IndexOf("osm:way:1 ", StringComparison.Ordinal) >= 0,
                "both halves end on the street: " + crossing.Position + " on " + crossing.RoadFeature);

            RoadSubmission bike = paths.Network.Submissions.Single(s => s.SourceId == "osm:way:40");
            var roadEnds = roads.Submissions.SelectMany(s => new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) }).ToList();
            Check(roadEnds.Any(e => (e.Item1 == bike.StartEndpoint && e.Item2.X == bike.Start.X && e.Item2.Z == bike.Start.Z)
                                  || (e.Item1 == bike.EndEndpoint && e.Item2.X == bike.End.X && e.Item2.Z == bike.End.Z)),
                "the cycleway shares the street's end node, bit for bit: " + bike);
            PathType bikeType = RoadsLayerTests.FixtureCatalogue().Paths.Single(t => t.PrefabId == bike.PrefabId);
            Check(bikeType.BikeForwardLanes > 0 && bikeType.BikeBackwardLanes > 0 && bikeType.PedestrianLanes == 0, "the cycleway is a two-way cycle path: " + bike.PrefabId);
            return 8;
        }

        /// <summary>
        /// Path types follow who may use the way (the synthetic map lies on the French-Italian border, where pedestrians may
        /// not use an untagged cycleway): footways, paths and steps are footpaths, a pedestrian street the
        /// wide one; a cycleway walkers may use and a path designated for bikes carry both; bike-only
        /// paths only for an untagged cycleway here, foot=no, or a cycleway with its footway mapped apart.
        /// </summary>
        private static async Task<int> WalkersGetFootpathsAndSharedPaths()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -400, 0).Node(2, 400, 0);
            var ways = new (long Id, (string, string)[] Tags, string Expect)[]
            {
                (10, new[] { ("highway", "footway"), ("name", "A") }, "walk"),
                (11, new[] { ("highway", "path"), ("name", "B") }, "walk"),
                (12, new[] { ("highway", "steps"), ("name", "C") }, "walk"),
                (13, new[] { ("highway", "pedestrian"), ("name", "D") }, "wide"),
                (14, new[] { ("highway", "cycleway"), ("foot", "yes"), ("name", "E") }, "both"),
                (15, new[] { ("highway", "cycleway"), ("segregated", "no"), ("name", "F") }, "both"),
                (16, new[] { ("highway", "path"), ("bicycle", "designated"), ("name", "G") }, "both"),
                (17, new[] { ("highway", "cycleway"), ("foot", "no"), ("name", "H") }, "bike"),
                (18, new[] { ("highway", "cycleway"), ("sidewalk", "separate"), ("foot", "permissive"), ("name", "I") }, "both"),
                (19, new[] { ("highway", "cycleway"), ("sidewalk:both", "separate"), ("name", "J") }, "bike"),
                (20, new[] { ("highway", "cycleway"), ("name", "K") }, "bike"),
            };
            for (int i = 0; i < ways.Length; i++)
            {
                long a = 100 + 2 * i, b = a + 1;
                osm.Node(a, -300, -400 + 70 * i).Node(b, 300, -400 + 70 * i).Way(ways[i].Id, ways[i].Tags, a, b);
            }
            osm.Way(1, new[] { ("highway", "residential"), ("name", "Main Street") }, 1, 2);
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Streets, Layer.Roads, Layer.Paths);
            PathsPlan paths = result.Plan.Paths ?? throw new Exception("paths were not planned: " + Reasons(result));
            var types = RoadsLayerTests.FixtureCatalogue().Paths.ToDictionary(t => t.PrefabId);
            string Kind(PathType t) => (t.PedestrianLanes ?? 0) > 0 && (t.BikeForwardLanes ?? 0) > 0 ? "both" : (t.PedestrianLanes ?? 0) > 0 ? (t.WidthMeters >= 6 ? "wide" : "walk") : "bike";
            string Got(long id) => paths.Network.Submissions.FirstOrDefault(p => p.SourceId == "osm:way:" + id)?.PrefabId ?? "nothing";
            string[] wrong = ways.Where(w => Got(w.Id) == "nothing" || Kind(types[Got(w.Id)]) != w.Expect).Select(w => w.Id + " expected " + w.Expect + ", got " + Got(w.Id)).ToArray();
            Check(wrong.Length == 0, "each path gets the type its users need: " + string.Join("; ", wrong));
            Check(types["PathwayPrefab:Pavement Path"].PedestrianLanes > 0 && types["PathwayPrefab:TwoWayBikePath"].PedestrianLanes == 0 && types["PathwayPrefab:PedestrianPathWithBikeLanes"].BikeForwardLanes > 0,
                "the exported lanes: Pavement Path walks, TwoWayBikePath is bike-only, PedestrianPathWithBikeLanes carries both");
            Check(result.Report.Layers.Single(l => l.Layer == Layer.Paths).Notes.Any(n => n.Contains("not allowed by default in ")), "the report says which country's default was used: "
                + string.Join(" | ", result.Report.Layers.Single(l => l.Layer == Layer.Paths).Notes));
            return 3;
        }

        /// <summary>
        /// Paths drawn beside a street a few metres from its edge are the street's own sidewalk and
        /// cycle track and are left out with that reason; a park path 30 m away is built.
        /// </summary>
        private static async Task<int> PathsBesideARoadAreItsSidewalk()
        {
            ImportResult result = await new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -400, 0).Node(2, 0, 0).Node(3, 400, 0)
                .Node(10, -300, 11).Node(11, 300, 11)
                .Node(20, -300, -11).Node(21, 300, -11)
                .Node(30, -300, 40).Node(31, 300, 40)
                .Way(1, new[] { ("highway", "secondary"), ("name", "Covell Boulevard") }, 1, 2, 3)
                .Way(10, new[] { ("highway", "footway"), ("name", "North Walk") }, 10, 11)
                .Way(20, new[] { ("highway", "cycleway"), ("foot", "no"), ("name", "South Track") }, 20, 21)
                .Way(30, new[] { ("highway", "footway"), ("name", "Park Walk") }, 30, 31)
                .PlanLayersAsync(DetailLevel.Streets, Layer.Roads, Layer.Paths);
            PathsPlan paths = result.Plan.Paths ?? throw new Exception("paths were not planned: " + Reasons(result));
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Paths);
            ReportEntry walk = Entry(report, "osm:way:10"), track = Entry(report, "osm:way:20"), park = Entry(report, "osm:way:30");
            Check(walk.Outcome == Outcome.Skipped && walk.Reason.Contains("the road's own sidewalk") && !paths.Network.Submissions.Any(s => s.SourceId == "osm:way:10"),
                "a footway beside the street is its sidewalk: " + walk.Outcome + " " + walk.Reason);
            Check(track.Outcome == Outcome.Skipped && track.Reason.Contains("kerb-side cycle track"), "a cycle track beside the street is left for the road: " + track.Outcome + " " + track.Reason);
            Check(park.Outcome != Outcome.Skipped && paths.Network.Submissions.Any(s => s.SourceId == "osm:way:30"), "a park path 30 m away is built: " + park.Outcome + " " + park.Reason);
            return 3;
        }

        /// <summary>
        /// A footway crossing a ground-level railway at a mapped node: it is cut there and both halves
        /// join the track piece (an attachment the Mod splits the track at, as a road at a level
        /// crossing); a footway passing near the track without a shared node is not pulled onto it;
        /// the tracks are planned exactly as without paths.
        /// </summary>
        private static async Task<int> PathsCrossTracksAtGrade()
        {
            RoadsCleanupTests.SyntheticOsm Osm() => new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0)
                .Node(51, -300, -100).Node(52, 0, -100).Node(53, 300, -100)
                .Node(61, 0, -250)
                .Node(71, 100, -250).Node(72, 100, -115)
                .Way(1, new[] { ("highway", "residential"), ("name", "Main Street") }, 1, 2, 3)
                .Way(50, new[] { ("railway", "rail") }, 51, 52, 53)
                .Way(60, new[] { ("highway", "footway"), ("name", "Station Walk") }, 61, 52, 2)
                .Way(70, new[] { ("highway", "footway"), ("name", "Siding Walk") }, 71, 72);
            ImportResult without = await Osm().PlanLayersAsync(DetailLevel.Streets, Layer.Roads, Layer.Rail);
            ImportResult result = await Osm().PlanLayersAsync(DetailLevel.Streets, Layer.Roads, Layer.Rail, Layer.Paths);
            RailPlan rail = result.Plan.Rail ?? throw new Exception("rail was not planned: " + string.Join("; ", result.Report.Layers.Single(l => l.Layer == Layer.Rail).Entries.Select(e => e.Feature + ": " + e.Reason)));
            PathsPlan paths = result.Plan.Paths ?? throw new Exception("paths were not planned: " + Reasons(result));
            Check(rail.Tracks.Submissions.Count > 0 && rail.Tracks.Submissions.Count == without.Plan.Rail!.Tracks.Submissions.Count
                && rail.Tracks.Submissions.Zip(without.Plan.Rail.Tracks.Submissions, (a, b) => a.Start.X == b.Start.X && a.End.X == b.End.X && a.StartEndpoint == b.StartEndpoint).All(x => x),
                "the tracks are planned exactly as without paths");

            RoadSubmission[] walk = paths.Network.Submissions.Where(s => s.SourceId == "osm:way:60").ToArray();
            string[] ends = walk.Select(s => s.StartEndpoint).Concat(walk.Select(s => s.EndEndpoint)).ToArray();
            PathAttachment[] onTrack = paths.Attachments.Where(a => rail.Tracks.Submissions.Contains(a.Road) && ends.Contains(a.Endpoint)).ToArray();
            Check(walk.Length >= 2 && onTrack.Length == 1 && ends.Count(e => e == onTrack[0].Endpoint) == 2
                && Math.Abs(onTrack[0].Position.X) < 0.5 && Math.Abs(onTrack[0].Position.Z + 100) < 0.5,
                "the footway is cut where it crosses the track and both halves join it: " + string.Join(", ", walk.Select(s => s.ToString())) + " / " + string.Join(", ", paths.Attachments.Select(a => a.Endpoint + " " + a.RoadFeature)));
            RoadSubmission[] siding = paths.Network.Submissions.Where(s => s.SourceId == "osm:way:70").ToArray();
            Check(siding.Length > 0 && !paths.Attachments.Any(a => siding.Any(s => s.StartEndpoint == a.Endpoint || s.EndEndpoint == a.Endpoint))
                && siding.All(s => Math.Abs(s.End.Z + 115) < 0.5 || Math.Abs(s.Start.Z + 115) < 0.5),
                "a footway ending near the track without a shared node stays where it is: " + string.Join(", ", siding.Select(s => s.ToString())));
            return 3;
        }

        /// <summary>
        /// Volos, 2026-12-03: the Volos - Milies heritage railway is tagged railway=narrow_gauge and
        /// highway=footway on one way. It is built as the railway, the footway is skipped with that
        /// reason, and the other paths of the map are still planned (they were all lost).
        /// </summary>
        private static async Task<int> ARailwayAlsoMappedAsAFootwayIsBuiltAsTheRailway()
        {
            ImportResult result = await new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0)
                .Node(51, -300, -100).Node(52, 0, -100).Node(53, 300, -100)
                .Way(1, new[] { ("highway", "residential"), ("name", "Main Street") }, 1, 2, 3)
                .Way(50, new[] { ("railway", "rail"), ("highway", "footway"), ("name", "Heritage Line") }, 51, 52, 53)
                .Way(60, new[] { ("highway", "footway"), ("name", "Station Walk") }, 52, 2)
                .PlanLayersAsync(DetailLevel.Streets, Layer.Roads, Layer.Rail, Layer.Paths);
            PathsPlan paths = result.Plan.Paths ?? throw new Exception("paths were not planned: " + Reasons(result));
            Check(result.Plan.Rail != null && result.Plan.Rail.Tracks.Submissions.Any(s => s.SourceId == "osm:way:50"), "the way is built as the railway");
            Check(paths.Network.Submissions.Any(s => s.SourceId == "osm:way:60") && paths.Network.Submissions.All(s => s.SourceId != "osm:way:50"),
                "the other paths are planned and the railway is not also a path: " + string.Join(", ", paths.Network.Submissions.Select(s => s.SourceId)));
            Check(result.Report.Layers.Single(l => l.Layer == Layer.Paths).Entries.Any(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("also mapped as a railway or road")),
                "the footway on the railway is reported as skipped with its reason: " + Reasons(result));
            return 3;
        }

        /// <summary>
        /// A recorded place at Streets: every way the Roads Layer counted as a path ends in the Paths
        /// report exactly once (as built, approximated or skipped); the planned cycle paths are
        /// joined to the street network; no planned path runs inside a road's outline.
        /// </summary>
        private static async Task<int> EveryPathIsReportedAndJoined(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.Roundabouts, Layer.Paths }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue, RoadRetryPause = TimeSpan.Zero
            }, recorded, null, CancellationToken.None);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Paths);
            LayerReport roadsLayer = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception(place.Name + ": no roads planned");
            PathsPlan paths = result.Plan.Paths ?? throw new Exception(place.Name + ": no paths planned: " + Reasons(result));
            IReadOnlyList<RoadSubmission> pieces = paths.Network.Submissions;

            // Every way the Roads Layer left to the paths Layer, once.
            int counted = roadsLayer.Entries.Where(e => e.Outcome == Outcome.Skipped && e.Feature == "Paths").Sum(e => e.Count);
            int reported = layer.Entries.Sum(e => e.Count);
            var single = layer.Entries.Where(e => e.Feature.StartsWith("path osm:way:", StringComparison.Ordinal)).Select(e => e.Feature.Split(' ')[1]).ToArray();
            Check(counted > 0 && reported == counted && single.Distinct(StringComparer.Ordinal).Count() == single.Length,
                place.Name + ": every path way is in the Paths report once: " + reported + " reported of " + counted);
            Check(pieces.All(s => single.Contains(s.SourceId)), place.Name + ": every planned piece belongs to a reported path");

            // Cycle paths joined to the streets: components of the path network that reach a road endpoint or a join on a road.
            var widths = catalogue.Paths.ToDictionary(t => t.PrefabId, t => t);
            var onRoads = new HashSet<string>(roads.Submissions.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Concat(paths.Attachments.Select(a => a.Endpoint)), StringComparer.Ordinal);
            var parent = new Dictionary<string, string>(StringComparer.Ordinal);
            string Find(string x) { while (parent.TryGetValue(x, out string? p) && p != x) x = parent[x] = parent.TryGetValue(p, out string? q) ? q : p; return x; }
            foreach (RoadSubmission s in pieces)
            {
                foreach (string e in new[] { s.StartEndpoint, s.EndEndpoint }) if (!parent.ContainsKey(e)) parent[e] = e;
                parent[Find(s.StartEndpoint)] = Find(s.EndEndpoint);
            }
            var joined = new HashSet<string>(onRoads.Where(parent.ContainsKey).Select(Find), StringComparer.Ordinal);
            RoadSubmission[] cycle = pieces.Where(s => widths.TryGetValue(s.PrefabId, out PathType? t) && (t.BikeForwardLanes ?? 0) > 0).ToArray();
            double cycleKm = cycle.Sum(Length) / 1000d, joinedKm = cycle.Where(s => joined.Contains(Find(s.StartEndpoint))).Sum(Length) / 1000d;
            double share = cycleKm > 0 ? joinedKm / cycleKm : 0;

            // Inside a road's outline: three quarters of a piece's samples away from its joins within a road's half width.
            var roadWidths = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First().WidthMeters);
            var grid = new Dictionary<(int, int), List<(double X, double Z, double Half)>>();
            foreach (RoadSubmission r in roads.Submissions)
                foreach ((double x, double z) in Samples(r, 1d))
                {
                    var cell = ((int)Math.Floor(x / 20), (int)Math.Floor(z / 20));
                    if (!grid.TryGetValue(cell, out var l)) grid[cell] = l = new List<(double, double, double)>();
                    l.Add((x, z, roadWidths[r.PrefabId] / 2d));
                }
            int insideRoad = 0;
            // Raised and lowered pieces pass over or under the roads.
            foreach (RoadSubmission s in pieces.Where(p => p.Level == 0))
            {
                // Where a piece joins a road it crosses the road's outline to reach the centre line (16 m: the widest road's half width and a path's width).
                bool ByJoin((double X, double Z) p, string id, RoadPoint end) => onRoads.Contains(id) && (p.X - end.X) * (p.X - end.X) + (p.Z - end.Z) * (p.Z - end.Z) < 16d * 16d;
                (double X, double Z)[] samples = Samples(s, 2d).Where(p => !ByJoin(p, s.StartEndpoint, s.Start) && !ByJoin(p, s.EndEndpoint, s.End)).ToArray();
                if (samples.Length < 4) continue; // under 6 m away from its joins: part of the junction
                int inside = samples.Count(p =>
                {
                    int cx = (int)Math.Floor(p.X / 20), cz = (int)Math.Floor(p.Z / 20);
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dz = -1; dz <= 1; dz++)
                            if (grid.TryGetValue((cx + dx, cz + dz), out var l) && l.Any(q => (q.X - p.X) * (q.X - p.X) + (q.Z - p.Z) * (q.Z - p.Z) < q.Half * q.Half)) return true;
                    return false;
                });
                if (inside >= 0.75 * samples.Length) insideRoad++;
            }

            // Collapsed roundabouts: the game builds the ring, so no path ends inside it (a join moves out onto an approach road).
            var rings = roads.RoundaboutSources.Where(r => r.Handling == RoundaboutHandling.Collapsed && r.RadiusMetres > 0).ToArray();
            string[] inRing = pieces.SelectMany(s => new[] { (s.Start, s.StartEndpoint, s), (s.End, s.EndEndpoint, s) })
                .Where(p => rings.Any(r => Math.Sqrt((p.Item1.X - r.Centre.X) * (p.Item1.X - r.Centre.X) + (p.Item1.Z - r.Centre.Z) * (p.Item1.Z - r.Centre.Z)) < r.RadiusMetres + r.WidestRoadMetres / 2d + 5.5d))
                .Select(p => p.Item1 + " " + p.Item2 + " " + p.Item3.Feature).ToArray();
            int beside = layer.Entries.Count(e => e.Reason.Contains("within 8 m of its edge")), roundAbout = layer.Entries.Count(e => e.Reason.Contains("roundabout at"));
            Console.WriteLine("  " + place.Name + " paths: " + pieces.Count + " pieces (" + string.Join(", ", pieces.GroupBy(s => s.PrefabId).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Count() + " " + g.Key))
                + "), " + paths.Attachments.Count + " joins mid-road; cycle " + cycleKm.ToString("0.0", CultureInfo.InvariantCulture) + " km, "
                + (share * 100).ToString("0", CultureInfo.InvariantCulture) + "% joined to streets; inside a road " + insideRoad
                + "; " + beside + " ways with pieces left as a road's sidewalk or cycle track, " + roundAbout + " at " + rings.Length + " collapsed roundabouts"
                + "; report " + layer.Built + " built, " + layer.Approximated + " approximated, " + layer.Skipped + " skipped ("
                + string.Join("; ", layer.Entries.Where(e => e.Count > 1).Select(e => e.Count + " " + e.Feature)) + ")");
            if (place == TestPlaces.Davis)
                foreach (RoadSubmission s in cycle.Where(s => s.Name.Length > 0).GroupBy(s => s.Name).Select(g => g.First()).Take(12))
                    Console.WriteLine("    " + s.Name + " (" + s.SourceId + ") at " + s.Start);

            // Amsterdam is the ticket's place; elsewhere a stray piece at a junction the two measures see differently is tolerated.
            Check(place == TestPlaces.Amsterdam ? insideRoad == 0 : insideRoad <= pieces.Count / 1000, place.Name + ": no path runs inside a road's outline (" + insideRoad + " pieces)");
            Check(inRing.Length == 0, place.Name + ": no path ends inside a collapsed roundabout's ring: " + string.Join(", ", inRing.Take(5)));

            // Ticket #86: no ground piece shorter than the game's shortest path between two path
            // junctions (the game can neither build nor force it), and no piece built twice.
            var arms = pieces.Where(s => s.Level == 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            int connectors = pieces.Count(s => s.Level == 0 && s.StartEndpoint != s.EndEndpoint && !onRoads.Contains(s.StartEndpoint) && !onRoads.Contains(s.EndEndpoint)
                && arms[s.StartEndpoint] >= 2 && arms[s.EndEndpoint] >= 2 && Math.Max(arms[s.StartEndpoint], arms[s.EndEndpoint]) >= 3
                && Length(s) < 2 * (Math.Max(widths[s.PrefabId].WidthMeters / 2d, Math.Max(widths[s.PrefabId].MinimumEdgeLengthMeters ?? 0d, 2d)) + 0.16));
            int doubled = PathJoins.Doubles(pieces).Count(d => d);
            Console.WriteLine("    " + place.Name + ": " + connectors + " ground pieces under the game's shortest path between two path junctions, " + doubled + " pieces repeating another");
            Check(connectors <= pieces.Count / 1000, place.Name + ": two path junctions closer than the game's shortest path are one (" + connectors + " short connectors left)");
            Check(doubled <= pieces.Count / 1000, place.Name + ": no path piece is built twice between the same two junctions (" + doubled + ")");
            if (place == TestPlaces.Davis)
            {
                // The coordinator's example: Hutchison Drive / Sage Street, collapsed into the game's roundabout.
                ReportEntry[] covell = layer.Entries.Where(e => e.Reason.Contains("within 8 m of its edge") && e.Reason.Contains("Covell")).ToArray();
                var covellIds = new HashSet<string>(covell.Select(e => e.Feature.Split(' ')[1]), StringComparer.Ordinal);
                RoadSubmission[] covellKept = pieces.Where(s => covellIds.Contains(s.SourceId)).ToArray();
                Console.WriteLine("    left as East Covell Boulevard's sidewalk: " + covell.Length + " ways; still built of them: " + covellKept.Length + " pieces, "
                    + covellKept.Sum(Length).ToString("0", CultureInfo.InvariantCulture) + " m, longest " + (covellKept.Length == 0 ? 0 : covellKept.Max(Length)).ToString("0", CultureInfo.InvariantCulture) + " m");
                Check(covell.Length > 0, "davis: the paths along East Covell Boulevard are the road's own sidewalk");
                Check(layer.Notes.Any(n => n.Contains("allowed by default in the United States")), "davis: untagged cycleways are shared, by the US default");
                Check(rings.Any(r => r.Names.Any(n => n.Contains("Hutchison"))), "davis: the Hutchison Drive roundabout is collapsed (" + string.Join("; ", rings.SelectMany(r => r.Names).Distinct()) + ")");
                // Walking paths are footpaths: most Davis paths carry pedestrians, few are bike-only.
                int walkable = pieces.Count(s => widths.TryGetValue(s.PrefabId, out PathType? t) && (t.PedestrianLanes ?? 0) > 0);
                Check(walkable >= 0.9 * pieces.Count, "davis: walkers can use nine in ten path pieces (" + walkable + " of " + pieces.Count + ")");
            }
            if (place == TestPlaces.Amsterdam)
            {
                Check(cycleKm > 100, "amsterdam: the cycle network is present: " + cycleKm.ToString("0", CultureInfo.InvariantCulture) + " km");
                Check(share > 0.9, "amsterdam: the cycle network is joined to the streets: " + (share * 100).ToString("0", CultureInfo.InvariantCulture) + "%");
                return 8;
            }
            return place == TestPlaces.Davis ? 10 : 6;
        }

        /// <summary>
        /// Ticket #92 (in-game flags of build 8f90ff74): the game set aside a quarter to a third of the
        /// path pieces whose outline touches a road's away from their joins, or that end unjoined
        /// against a road or another path, against 5-8% of the rest. In the plan: no path end lies
        /// against a road's outline unjoined, no piece runs mostly on a road's outline, and no dead end
        /// lies against another path's outline without sharing its node. Every source way still ends in
        /// the report once.
        /// </summary>
        private static async Task<int> PathsKeepClearOfRoadOutlines(TestPlace place, DetailLevel detail)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.Roundabouts, Layer.Rail, Layer.Paths }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue, DetailLevel = detail, RoadRetryPause = TimeSpan.Zero
            }, recorded, null, CancellationToken.None);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Paths);
            LayerReport roadsLayer = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            PathsPlan paths = result.Plan.Paths ?? throw new Exception(place.Name + ": no paths planned: " + Reasons(result));
            var roads = result.Plan.Roads!.Submissions.Concat(result.Plan.Rail?.Tracks.Submissions.Where(s => s.Level == 0) ?? Enumerable.Empty<RoadSubmission>()).ToList();
            PathClashes.Counts clashes = PathClashes.Predict(roads, paths, ShapeModel.Widths(catalogue));
            int counted = roadsLayer.Entries.Where(e => e.Outcome == Outcome.Skipped && e.Feature == "Paths").Sum(e => e.Count);
            int reported = layer.Entries.Sum(e => e.Count);
            string Left(string phrase) => layer.Entries.Count(e => e.Reason.Contains(phrase)).ToString(CultureInfo.InvariantCulture);
            Console.WriteLine("  " + place.Name + " (" + detail + ") paths: " + paths.Network.Submissions.Count + " pieces, " + paths.Attachments.Count + " joins mid-road; " + clashes
                + "; ways with pieces left out: inside a road " + Left("runs inside the width of") + ", on a road's outline " + Left("runs on the outline of") + ", beside a road " + Left("within 8 m of its edge")
                + ", ends moved onto a road " + Left("onto a road it reached") + ", dead ends joined to a path " + Left("joined to the path it reached")
                + "; report " + layer.Built + " built, " + layer.Approximated + " approximated, " + layer.Skipped + " skipped");
            // What is left: nodes kept free for the ramps of path bridges and tunnels, ends against ground
            // tracks (a path joins a track only at a node they share) or at a raised road's end, and dead
            // ends whose path is shorter than the game's shortest path (before ticket #92: 197-4,419 ends
            // against roads, 63-917 pieces mostly on an outline, 74-580 dead ends against paths).
            int allowed = Math.Max(1, clashes.Pieces / 200);
            Check(reported == counted, place.Name + ": every path way is in the Paths report once (" + reported + " of " + counted + ")");
            Check(clashes.EndsAgainstRoads <= allowed, place.Name + ": no path end lies against a road's outline without joining it (" + clashes.EndsAgainstRoads + ")");
            Check(clashes.MostlyOnRoadOutline <= allowed, place.Name + ": no path piece runs mostly on a road's outline (" + clashes.MostlyOnRoadOutline + ")");
            Check(clashes.DeadEndsAgainstPaths <= allowed, place.Name + ": no path dead end lies against another path without joining it (" + clashes.DeadEndsAgainstPaths + ")");
            return 4 + PathsMeetRoadsSquare(place, catalogue, roads, paths);
        }

        /// <summary>
        /// Ticket #103 (first-pass flags of 237c5985): path ends leaving a road node at under 75 degrees
        /// to the road were refused as an invalid shape 26-70% of the time, square ones 10-19%. Joins at
        /// road dead ends, at junctions, at 60-75 degrees and on short pieces are squared too, wherever
        /// the shape model expects that to clear a fold; the model never expects more folds than before.
        /// </summary>
        private static int PathsMeetRoadsSquare(TestPlace place, RoadCatalogue catalogue, List<RoadSubmission> roads, PathsPlan paths)
        {
            int oblique = PathJoins.ObliqueRoadJoins(roads, paths);
            List<RoadSubmission> held = PathClashes.SplitAtJoins(roads.Where(r => r.Level == 0), paths.Attachments);
            var ground = paths.Network.Submissions.Where(s => s.Level == 0).ToList();
            IReadOnlyList<GameShape.Fold> folds = GameShape.Predict(held.Concat(ground).ToList(), GameShape.Nets(catalogue));
            var pathPieces = new HashSet<RoadSubmission>(ground);
            int nodeFolds = folds.Count(f => pathPieces.Contains(f.Piece) && f.Part != GameShape.Part.Edge);
            Console.WriteLine("  " + place.Name + " paths meeting roads: " + oblique + " ends under 75 degrees at a road node; shape model: " + nodeFolds + " path node folds, " + folds.Count + " folds in all");
            // Before ticket #103 (oblique ends, path node folds, folds in all): Davis 381, 514, 893; San Francisco 2,000, 1,780, 4,356;
            // Monaco 1,089, 1,019, 2,348; Amsterdam 7,105, 6,144, 9,988. After: 222, 350, 720; 1,584, 1,364, 3,931; 890, 770, 2,095; 6,202, 5,025, 8,827.
            (int Oblique, int NodeFolds, int Folds) ceiling = place == TestPlaces.Davis ? (240, 380, 760) : place == TestPlaces.SanFrancisco ? (1700, 1480, 4100) : place == TestPlaces.Monaco ? (950, 840, 2200) : (6500, 5400, 9300);
            Check(oblique <= ceiling.Oblique, place.Name + ": path ends meeting a road under 75 degrees (" + oblique + ", at most " + ceiling.Oblique + ")");
            Check(nodeFolds <= ceiling.NodeFolds, place.Name + ": path node folds (" + nodeFolds + ", at most " + ceiling.NodeFolds + ")");
            Check(folds.Count <= ceiling.Folds, place.Name + ": folds in all (" + folds.Count + ", at most " + ceiling.Folds + ")");
            return 3;
        }

        /// <summary>
        /// One street with a cycleway on a national cycle route, a cycleway on no route, a named and an
        /// unnamed footway, and a pedestrian street: Main roads plans the route's cycleway only,
        /// Streets adds the other cycleway, the named footway and the pedestrian street, Everything
        /// every path; what a level leaves out is counted under a summary that names the level that
        /// includes it.
        /// </summary>
        private static async Task<int> PathsFollowTheDetailLevel()
        {
            RoadsCleanupTests.SyntheticOsm Osm() => new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -300, 0).Node(2, -100, 0).Node(3, 100, 0).Node(4, 300, 0)
                .Node(11, -300, 200).Node(12, -100, 200).Node(13, 100, 200).Node(14, 300, 200).Node(15, 300, -200)
                .Way(1, new[] { ("highway", "primary"), ("name", "High Street") }, 1, 2, 3, 4)
                .Way(10, new[] { ("highway", "cycleway") }, 1, 11)
                .Way(20, new[] { ("highway", "cycleway") }, 2, 12)
                .Way(30, new[] { ("highway", "footway"), ("name", "Mill Lane") }, 3, 13)
                .Way(40, new[] { ("highway", "footway") }, 4, 14)
                .Way(50, new[] { ("highway", "pedestrian"), ("name", "Market") }, 4, 15)
                .Relation(90, new[] { ("type", "route"), ("route", "bicycle"), ("network", "ncn") }, 10);
            var planned = new Dictionary<DetailLevel, string[]>();
            LayerReport? streets = null;
            foreach (DetailLevel level in new[] { DetailLevel.MainRoads, DetailLevel.Streets, DetailLevel.Everything })
            {
                ImportResult result = await Osm().PlanLayersAsync(level, Layer.Roads, Layer.Paths);
                planned[level] = (result.Plan.Paths?.Network.Submissions ?? Array.Empty<RoadSubmission>()).Select(s => s.SourceId).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToArray();
                if (level == DetailLevel.Streets) streets = result.Report.Layers.Single(l => l.Layer == Layer.Paths);
            }
            Check(planned[DetailLevel.MainRoads].SequenceEqual(new[] { "osm:way:10" }), "Main roads: the national cycle route only: " + string.Join(", ", planned[DetailLevel.MainRoads]));
            Check(planned[DetailLevel.Streets].SequenceEqual(new[] { "osm:way:10", "osm:way:20", "osm:way:30", "osm:way:50" }), "Streets: cycleways, the named footway and the pedestrian street: " + string.Join(", ", planned[DetailLevel.Streets]));
            Check(planned[DetailLevel.Everything].Length == 5, "Everything: every path: " + string.Join(", ", planned[DetailLevel.Everything]));
            Check(streets!.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Count == 1 && e.Reason.Contains("included from Everything")), "Streets counts the unnamed footway as included from Everything: " + string.Join("; ", streets.Entries.Select(e => e.Feature + ": " + e.Reason)));
            Check(streets.Notes.Any(n => n.StartsWith("Detail level Streets", StringComparison.Ordinal)), "the report says which paths the level includes");
            return 5;
        }

        /// <summary>
        /// A footbridge over a street (no shared node) is raised over it by the roads' clearance and
        /// comes down to the ground at its ends; a footway in a tunnel under it is lowered under the
        /// street to the path tunnel depth, its portals at the ground; a footbridge over nothing is
        /// built at ground level, approximated. The street is planned exactly as without paths.
        /// </summary>
        private static async Task<int> PathBridgesAndTunnelsAreGradeSeparated()
        {
            RoadsCleanupTests.SyntheticOsm Osm() => new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -300, 0).Node(2, 300, 0)
                .Node(10, -50, -150).Node(11, -50, 150).Node(20, 50, -150).Node(21, 50, 150).Node(30, -200, 200).Node(31, 200, 200)
                .Node(40, -250, -100).Node(41, -120, -100).Node(50, 150, -100).Node(51, 260, -100)
                .Way(1, new[] { ("highway", "residential"), ("name", "Main Street") }, 1, 2)
                .Way(10, new[] { ("highway", "footway"), ("name", "Over"), ("bridge", "yes"), ("layer", "1") }, 10, 11)
                .Way(20, new[] { ("highway", "footway"), ("name", "Under"), ("tunnel", "yes"), ("layer", "-1") }, 20, 21)
                .Way(30, new[] { ("highway", "footway"), ("name", "Boardwalk"), ("bridge", "yes") }, 30, 31)
                // Ticket #95: a passage in the rock and a stair below ground that pass under nothing planned.
                .Way(40, new[] { ("highway", "footway"), ("name", "Rock Passage"), ("tunnel", "yes"), ("layer", "-2") }, 40, 41)
                .Way(50, new[] { ("highway", "steps"), ("name", "Low Stair"), ("layer", "-1") }, 50, 51);
            ImportResult without = await Osm().PlanLayersAsync(DetailLevel.Streets, Layer.Roads);
            ImportResult result = await Osm().PlanLayersAsync(DetailLevel.Streets, Layer.Roads, Layer.Paths);
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Paths);
            PathsPlan paths = result.Plan.Paths ?? throw new Exception("paths were not planned: " + Reasons(result));
            ReportEntry over = Entry(report, "osm:way:10"), under = Entry(report, "osm:way:20"), boardwalk = Entry(report, "osm:way:30");
            Check(result.Plan.Roads!.Submissions.Count == without.Plan.Roads!.Submissions.Count && result.Plan.Roads.Submissions.All(s => s.Level == 0),
                "the street is planned as without paths");

            RoadSubmission[] bridge = paths.Network.Submissions.Where(s => s.SourceId == "osm:way:10").ToArray();
            Check(over.Outcome != Outcome.Skipped && bridge.Length > 0 && bridge.All(s => s.Level > 0), "the footbridge over the street is raised: " + over.Outcome + " " + over.Reason);
            double atStreet = HeightAt(bridge, 0d);
            Check(atStreet >= Bridges.RoadClearanceMetres - 0.05, "it clears the street by the roads' clearance: " + atStreet.ToString("0.0", CultureInfo.InvariantCulture) + " m");
            Check(EndElevations(bridge).All(e => Math.Abs(e) < 0.05), "it comes down to the ground at its ends");
            Check(bridge.All(s => Grade(s) <= PathGradeSeparation.Grade + 1e-6), "its ramps stay within the path grade: " + bridge.Max(Grade).ToString("0.000", CultureInfo.InvariantCulture));

            RoadSubmission[] tunnel = paths.Network.Submissions.Where(s => s.SourceId == "osm:way:20").ToArray();
            Check(under.Outcome != Outcome.Skipped && tunnel.Length > 0 && tunnel.All(s => s.Level < 0), "the footway in a tunnel is lowered: " + under.Outcome + " " + under.Reason);
            double belowStreet = HeightAt(tunnel, 0d);
            Check(belowStreet <= -PathGradeSeparation.TunnelDepthMetres + 0.05, "it passes the path tunnel depth under the street: " + belowStreet.ToString("0.0", CultureInfo.InvariantCulture) + " m");
            Check(EndElevations(tunnel).All(e => Math.Abs(e) < 0.05), "its portals are at the ground");

            Check(boardwalk.Outcome == Outcome.Approximated && boardwalk.Reason.Contains("ground level"), "a footbridge over nothing is built at ground level: " + boardwalk.Outcome + " " + boardwalk.Reason);
            Check(paths.Network.Submissions.Where(s => s.SourceId == "osm:way:30").All(s => s.Level == 0), "the boardwalk stays on the ground");

            // Ticket #95: path tunnels under nothing planned are built on the ground, approximated with the reason.
            foreach ((string id, string tag) in new[] { ("osm:way:40", "tunnel=yes"), ("osm:way:50", "layer=-1") })
            {
                ReportEntry e = Entry(report, id);
                RoadSubmission[] ps = paths.Network.Submissions.Where(s => s.SourceId == id).ToArray();
                Check(e.Outcome == Outcome.Approximated && e.Reason.Contains(tag) && e.Reason.Contains("passes under no planned road, track or water") && e.Reason.Contains("ground surface"),
                    id + ": a path tunnel under nothing is approximated on the ground, saying why: " + e.Outcome + " " + e.Reason);
                Check(ps.Length > 0 && ps.All(s => s.Level == 0 && s.StartElevationMetres == 0 && s.EndElevationMetres == 0), id + ": it is built at ground level");
            }
            return 13;
        }

        /// <summary>
        /// Davis (Streets) and Monaco (Everything, as the owner ran it) with terrain and water: path bridges
        /// over roads and water are raised, path tunnels lowered; every raised or lowered path piece
        /// keeps the path grade, joins meet at one height, a path end on a road stays at the ground,
        /// and every path bridge or tunnel left out says why. Davis: the greenbelt overpass over
        /// CA-113 near 38.5561, -121.7675 clears the motorway. Monaco: path tunnels are planned.
        /// </summary>
        private static async Task<int> PathBridgesAndTunnelsInRecordedPlaces(TestPlace place, DetailLevel detail)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts, Layer.Paths }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue, RoadRetryPause = TimeSpan.Zero, DetailLevel = detail
            }, recorded, null, CancellationToken.None);
            PathsPlan paths = result.Plan.Paths ?? throw new Exception(place.Name + ": no paths planned: " + Reasons(result));
            RoadsPlan roads = result.Plan.Roads!;
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Paths);
            RoadSubmission[] pieces = paths.Network.Submissions.ToArray();
            RoadSubmission[] raised = pieces.Where(s => s.Level > 0).ToArray(), lowered = pieces.Where(s => s.Level < 0).ToArray();
            int bridgeWays = raised.Select(s => s.SourceId).Distinct().Count(), tunnelWays = lowered.Select(s => s.SourceId).Distinct().Count();
            ReportEntry[] leftOut = layer.Entries.Where(e => e.Reason.Contains("the bridge was not built") || e.Reason.Contains("the tunnel was not built")).ToArray();
            Console.WriteLine("  " + place.Name + " path grade separation: bridges " + paths.Network.BridgesPlanned + " planned / " + paths.Network.BridgesSkipped + " left out, tunnels "
                + paths.Network.TunnelsPlanned + " planned / " + paths.Network.TunnelsSkipped + " left out; " + raised.Length + " raised pieces (" + bridgeWays + " ways, "
                + raised.Count(s => !catalogue.Paths.First(t => t.PrefabId == s.PrefabId).BuildsOnGround) + " on a bridge prefab), " + lowered.Length + " lowered pieces (" + tunnelWays + " ways); "
                + leftOut.Length + " path ways left out or cut: " + string.Join("; ", leftOut.Select(e => e.Reason.Length > 90 ? e.Reason.Substring(0, 90) : e.Reason).GroupBy(r => r).OrderByDescending(g => g.Count()).Take(4).Select(g => g.Count() + " " + g.Key)));

            // The path grade is the climb over the line between the ends at the ground (as for road ramps): at most that much steeper than the ground beneath.
            RoadSubmission[] steep = pieces.Where(s => s.Level != 0 && Grade(s) > PathGradeSeparation.Grade + GroundGrade(s) + 0.005).ToArray();
            Check(steep.Length == 0, place.Name + ": raised and lowered paths rise from the ground within the path grade: " + string.Join("; ", steep.Take(4).Select(s => s.Feature + " " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + ".." + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + " over " + Length(s).ToString("0", CultureInfo.InvariantCulture) + " m, grade " + Grade(s).ToString("0.000", CultureInfo.InvariantCulture) + " ground " + GroundGrade(s).ToString("0.000", CultureInfo.InvariantCulture))));
            var heights = new Dictionary<string, double>(StringComparer.Ordinal);
            int mismatched = 0;
            foreach (RoadSubmission s in pieces.Where(p => p.Level != 0))
                foreach ((string id, double h) in new[] { (s.StartEndpoint, s.StartElevationMetres), (s.EndEndpoint, s.EndElevationMetres) })
                {
                    if (heights.TryGetValue(id, out double known) && Math.Abs(known - h) > 0.05) mismatched++;
                    heights[id] = h;
                }
            foreach (RoadSubmission s in pieces.Where(p => p.Level == 0))
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint })
                    if (heights.TryGetValue(id, out double h) && Math.Abs(h) > 0.05) mismatched++;
            Check(mismatched == 0, place.Name + ": raised and lowered paths meet their neighbours at one height (" + mismatched + " joins differ)");
            // Ground-level roads (a path meeting a road bridge or tunnel is not planned to its height yet: counted).
            var onRoads = new HashSet<string>(roads.Submissions.Where(s => s.Level == 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Concat(paths.Attachments.Where(a => a.Road.Level == 0).Select(a => a.Endpoint)), StringComparer.Ordinal);
            var onGraded = new HashSet<string>(roads.Submissions.Where(s => s.Level != 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Concat(paths.Attachments.Where(a => a.Road.Level != 0).Select(a => a.Endpoint)), StringComparer.Ordinal);
            Console.WriteLine("    path ends on a raised or lowered road: " + pieces.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Where(onGraded.Contains).Distinct().Count());
            string[] raisedOnRoad = pieces.Where(s => s.Level != 0).SelectMany(s => new[] { (s.StartEndpoint, s.StartElevationMetres, s), (s.EndEndpoint, s.EndElevationMetres, s) })
                .Where(e => onRoads.Contains(e.Item1) && Math.Abs(e.Item2) > 0.05).Select(e => e.Item3.Feature + " " + e.Item2.ToString("0.0", CultureInfo.InvariantCulture) + " at " + e.Item1 + " [" + string.Join(", ", roads.Submissions.Where(r => r.StartEndpoint == e.Item1 || r.EndEndpoint == e.Item1).Select(r => r.Feature + " L" + r.Level)) + "]").ToArray();
            Check(raisedOnRoad.Length == 0, place.Name + ": a path meets a road at the ground: " + string.Join(", ", raisedOnRoad.Take(5)));
            Check(leftOut.All(e => e.Reason.Length > 30), place.Name + ": every path bridge or tunnel left out says why");

            if (place == TestPlaces.Davis)
            {
                MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
                Cs2HorizontalCoordinate at = context.RealToCS2(new Wgs84Coordinate(38.5561, -121.7675));
                RoadSubmission[] overpass = raised.Where(s => Math.Min(Dist(s.Start, new RoadPoint(at.X, at.Z)), Dist(s.End, new RoadPoint(at.X, at.Z))) < 150).ToArray();
                RoadCrossing[] over113 = overpass.SelectMany(s => s.Crossings).Where(c => (c.BeneathFeature.Contains("113") || c.BeneathFeature.Contains("Vic Fazio Highway"))).ToArray();
                Check(over113.Length > 0 && over113.All(c => c.DeckHeightMetres - c.BeneathHeightMetres >= Bridges.RoadClearanceMetres - 0.55),
                    "davis: the greenbelt overpass near 38.5561, -121.7675 is raised over CA-113 (Vic Fazio Highway): " + string.Join("; ", overpass.Select(s => s.Feature + " " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + ".." + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture)).Distinct().Take(6))
                    + " crossing " + string.Join(", ", overpass.SelectMany(s => s.Crossings).Select(c => c.BeneathFeature + " " + (c.DeckHeightMetres - c.BeneathHeightMetres).ToString("0.0", CultureInfo.InvariantCulture)).Distinct().Take(6)));
                Check(bridgeWays > 0, "davis: path bridges are raised");
            }
            if (place == TestPlaces.Monaco)
            {
                // Ticket #95 (the owner's Everything import, b3844c12): on the Rock, south of Avenue Saint-Martin and
                // Avenue de la Porte Neuve, footways and stairs were cut into the cliff as walled trenches: path
                // tunnels under the garden footways sank to 15 m and lowered the footways ramping down to them.
                // A path tunnel is lowered only under a planned road, track or water now; the rest are on the
                // ground, and steep ground pieces are cut so the game keeps them on the slope.
                MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
                Cs2HorizontalCoordinate sw = context.RealToCS2(new Wgs84Coordinate(43.7285, 7.4200)), ne = context.RealToCS2(new Wgs84Coordinate(43.7318, 7.4280));
                bool OnRock(RoadSubmission s) => Math.Min(s.Start.X, s.End.X) >= sw.X && Math.Max(s.Start.X, s.End.X) <= ne.X && Math.Min(s.Start.Z, s.End.Z) >= sw.Z && Math.Max(s.Start.Z, s.End.Z) <= ne.Z;
                RoadSubmission[] rock = pieces.Where(OnRock).ToArray();
                Check(rock.Length > 50 && rock.All(s => s.Level == 0), "monaco: every path piece on the Rock is at ground level: " + rock.Count(s => s.Level != 0) + " of " + rock.Length + " raised or lowered ("
                    + string.Join(", ", rock.Where(s => s.Level != 0).Select(s => s.Feature).Distinct().Take(5)) + ")");
                foreach (string id in new[] { "osm:way:731199050", "osm:way:731199049", "osm:way:167625722", "osm:way:176284698", "osm:way:435786137" })
                {
                    ReportEntry e = Entry(layer, id);
                    Check(e.Outcome == Outcome.Approximated && e.Reason.Contains("passes under no planned road, track or water"), "monaco: the Rock's path tunnel " + id + " is on the ground, approximated: " + e.Outcome + " " + e.Reason);
                }
                Func<double, double, double> ground = result.Plan.Terrain!.HeightAt;
                RoadSubmission[] walled = rock.Where(s => catalogue.Paths.Any(t => t.PrefabId == s.PrefabId && t.BuildsOnGround))
                    .Where(s => { var m = PathTerrain.Middle(s, catalogue.Paths.First(t => t.PrefabId == s.PrefabId).WidthMeters / 2d, PathTerrain.DefaultSlope, ground); return m.High >= PathTerrain.ElevationLimitMetres || m.Low <= -PathTerrain.ElevationLimitMetres; }).ToArray();
                // Before: 38 of 190 ground pieces 2 m or more off the slope (up to 5.4 m) besides the lowered ones; after,
                // 23 of 368 (up to 3.2 m): paths along the cliff edge (one edge over, one under the slope: cutting cannot
                // help) and stair parts already at the shortest the game builds.
                // Ticket #96 loosened this from at most 1 in 12 and none 3.5 m: cut parts are no shorter than 8 m now
                // (the game refused 9 in 10 under 7 m), so 42 of 279 stand 2 m or more off, the worst 4.5 m.
                double worstOff = walled.Length == 0 ? 0d : walled.Max(s => { var m = PathTerrain.Middle(s, catalogue.Paths.First(t => t.PrefabId == s.PrefabId).WidthMeters / 2d, PathTerrain.DefaultSlope, ground); return Math.Max(m.High, -m.Low); });
                // 2026-11-30 loosened from 1 in 6 and none 5 m: banks at the sea rise from the waterline by distance now
                // (SeaShaping.CliffRamp: no teeth along cliffs), which tilts the ground under the path along the Rock's
                // foot (osm:way:167014914): 49 of 278, the worst 8.3 m. A shore reach of 10 m instead of 21 m made it 16.4 m.
                Check(walled.Length <= rock.Length / 5 && worstOff < 9d, "monaco: the game keeps the Rock's ground paths on the slope (at most 1 in 5 standing 2 m off it, none 9 m): " + walled.Length + " of " + rock.Length + ", worst " + worstOff.ToString("0.0") + " m: "
                    + string.Join(", ", walled.Take(30).Select(s => { var m = PathTerrain.Middle(s, catalogue.Paths.First(t => t.PrefabId == s.PrefabId).WidthMeters / 2d, PathTerrain.DefaultSlope, ground); return s.PieceId + " " + RoadsFinishLength(s).ToString("0.0") + "m " + m.Low.ToString("0.0") + ".." + m.High.ToString("0.0"); })));
                // Ticket #96: no joint between cut parts meets straight on, where the game would join the parts
                // back into one edge (the owner's 1bf83bc0 run: 3,052 more pieces, 165 fewer edges, 2,506 refusals).
                var meeting = pieces.Where(s => s.Level == 0).SelectMany(s => new[] { (Id: s.StartEndpoint, S: s, AtStart: true), (Id: s.EndEndpoint, S: s, AtStart: false) })
                    .Where(e => e.Id.Contains(":terrain:", StringComparison.Ordinal)).GroupBy(e => e.Id).Where(g => g.Count() == 2).ToArray();
                int straightOn = meeting.Count(g =>
                {
                    var a = g.First(); var b = g.Last();
                    if (a.S.PrefabId != b.S.PrefabId) return false;
                    (double X, double Z) Out((string Id, RoadSubmission S, bool AtStart) e) => e.AtStart ? (e.S.Control1.X - e.S.Start.X, e.S.Control1.Z - e.S.Start.Z) : (e.S.Control2.X - e.S.End.X, e.S.Control2.Z - e.S.End.Z);
                    var u = Out(a); var v = Out(b);
                    return -(u.X * v.X + u.Z * v.Z) / Math.Sqrt((u.X * u.X + u.Z * u.Z) * (v.X * v.X + v.Z * v.Z)) >= PathTerrain.MergeCosine;
                });
                Check(meeting.Length > 100 && straightOn == 0, "monaco: no joint of the parts cut to follow the terrain meets straight on (the game would join them back): " + straightOn + " of " + meeting.Length);
                // Ticket #96 (the owner's cbabc26a run): 927 of 980 cut parts under 7 m between two joints were refused
                // as invalid shapes, 5 of 114 from 7 to 7.5 m. No cut part is shorter than 8 m now (unless the
                // water or the map edge cut it again afterwards: RoadsFinish, one in Monaco).
                bool LaterCut(string id) => id.StartsWith("sea-cut:", StringComparison.Ordinal) || id.StartsWith("water-cut:", StringComparison.Ordinal)
                    || id.StartsWith("shore-cut:", StringComparison.Ordinal) || id.StartsWith("map-edge:", StringComparison.Ordinal);
                RoadSubmission[] shortParts = pieces.Where(s => s.Level == 0 && (s.StartEndpoint.Contains(":terrain:", StringComparison.Ordinal) || s.EndEndpoint.Contains(":terrain:", StringComparison.Ordinal))
                    && !LaterCut(s.StartEndpoint) && !LaterCut(s.EndEndpoint) && RoadsFinishLength(s) < PathTerrain.ShortestPartMetres - 1e-6).ToArray();
                Check(shortParts.Length == 0, "monaco: no part cut to follow the terrain is shorter than " + PathTerrain.ShortestPartMetres + " m: " + shortParts.Length + " ("
                    + string.Join(", ", shortParts.Take(5).Select(s => s.PieceId + " " + RoadsFinishLength(s).ToString("0.0") + " " + s.StartEndpoint + " -> " + s.EndEndpoint)) + ")");
                // Lowered paths left: path tunnels under a road, track or water and their ramps (366 lowered pieces before).
                Check(lowered.Length < 120, "monaco: only path tunnels under something planned are lowered: " + lowered.Length + " lowered pieces");
                Check(tunnelWays >= 10, "monaco: path tunnels under roads are still planned: " + tunnelWays + " ways");
            }
            return place == TestPlaces.Monaco ? 17 : 6;
        }

        /// <summary>
        /// Ticket #95: the game's course heights for a ground path (CourseSplitSystem, 1.6.4f1): no lower
        /// than its neighbours less the slope per metre, the middle control points from those, the ends on
        /// the terrain. A 20 m path up a 50% slope stands 2.25 m over the ground at its middle (by hand:
        /// samples 0, 2 ... 10 m become 6, 6.8 ... 10; control points 7.33 and 8.67; middle 7.25 against 5),
        /// so the game would raise it with a wall. Cut into parts, it follows the slope; a flat path and a
        /// path across a gentle slope are left alone.
        /// </summary>
        private static int PathsFollowTheTerrain()
        {
            Func<double, double, double> slope = (x, z) => 0.5 * x;
            RoadSubmission Straight(string id, double x0, double z0, double x1, double z1) => new RoadSubmission("path " + id, id, id, "PathwayPrefab:Pavement Path", id + ":a", id + ":b",
                new RoadPoint(x0, z0), new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));
            RoadSubmission up = Straight("up", 0, 0, 20, 0);
            (double low, double high) = PathTerrain.Middle(up, 1.5, 0.2, slope);
            Check(Math.Abs(high - 2.25) < 0.01 && Math.Abs(low - 2.25) < 0.01, "a 20 m path up a 50% slope stands 2.25 m over its middle as the game plans it: " + low.ToString("0.00", CultureInfo.InvariantCulture) + ".." + high.ToString("0.00", CultureInfo.InvariantCulture));
            RoadSubmission longUp = Straight("long", 0, 0, 60, 0);
            PathTerrain.Outcome o = PathTerrain.Follow(longUp, 1.5, 0.2, 4.32, slope);
            Check(o.HighBefore >= PathTerrain.ElevationLimitMetres && o.Cut && o.High < PathTerrain.ElevationLimitMetres, "a 60 m path up a 50% slope is cut into parts that stay on it: "
                + o.HighBefore.ToString("0.0", CultureInfo.InvariantCulture) + " m -> " + o.High.ToString("0.0", CultureInfo.InvariantCulture) + " m in " + o.Parts.Count + " parts");
            bool chained = o.Parts[0].StartEndpoint == longUp.StartEndpoint && o.Parts[o.Parts.Count - 1].EndEndpoint == longUp.EndEndpoint
                && o.Parts.Zip(o.Parts.Skip(1), (a, b) => a.EndEndpoint == b.StartEndpoint && a.End.X == b.Start.X && a.End.Z == b.Start.Z).All(x => x);
            // Ticket #96: no part under PathTerrain.ShortestPartMetres (8 m), beyond the game's 7 m line for cut parts.
            Check(chained && o.Parts.All(p => Length(p) >= PathTerrain.ShortestPartMetres - 1e-6), "the parts meet end to end at shared joints, none shorter than "
                + PathTerrain.ShortestPartMetres + " m: " + string.Join(", ", o.Parts.Select(p => Length(p).ToString("0.0", CultureInfo.InvariantCulture))));
            Check(!PathTerrain.Follow(Straight("flat", 0, 0, 60, 0), 1.5, 0.2, 4.32, (x, z) => 3).Cut, "a flat path is not cut");
            Check(!PathTerrain.Follow(Straight("across", 0, 0, 0, 60), 1.5, 0.2, 4.32, (x, z) => 0.3 * x).Cut, "a path across a 30% slope is not cut (its edges stand 0.45 m off)");

            // Ticket #96: cut parts met end to end in a straight line, and the game joins two edges of one
            // prefab meeting straight on (within 1.8 degrees, cos 0.9995) at a node an earlier batch built
            // (Game.Tools.NodeReductionSystem, 1.6.4f1): Monaco 1bf83bc0 built 3,052 more path pieces than
            // b3844c12 and got 165 fewer edges, and 9 in 10 of the parts under 7 m were refused as invalid
            // shapes. Each joint now bends a little, so the game keeps the parts; the course hardly moves.
            double Bend(RoadSubmission a, RoadSubmission b)
            {
                double ax = a.End.X - a.Control2.X, az = a.End.Z - a.Control2.Z, bx = b.Control1.X - b.Start.X, bz = b.Control1.Z - b.Start.Z;
                return Math.Acos(Math.Max(-1, Math.Min(1, (ax * bx + az * bz) / Math.Sqrt((ax * ax + az * az) * (bx * bx + bz * bz))))) * 180 / Math.PI;
            }
            double[] bends = o.Parts.Zip(o.Parts.Skip(1), Bend).ToArray();
            Check(bends.All(d => Math.Cos(d * Math.PI / 180) < PathTerrain.MergeCosine && d <= 5), "every joint of the cut parts bends enough that the game keeps it (between "
                + Math.Acos(PathTerrain.MergeCosine) * 180 / Math.PI + " and 5 degrees): " + string.Join(", ", bends.Select(d => d.ToString("0.00", CultureInfo.InvariantCulture))));
            double drift = o.Parts.Max(p => Enumerable.Range(0, 11).Max(k => Math.Abs(At(p, k / 10d).Z)));
            Check(drift <= 0.15, "the bent parts stay on the mapped course (at most 0.15 m off it): " + drift.ToString("0.000", CultureInfo.InvariantCulture) + " m");

            // A cliff the game cannot lay a path on: between two level stretches the ground climbs 30 m in 10 m
            // (300%). Every part across it would stand metres over the slope; they are left out, the level
            // stretches are built.
            Func<double, double, double> cliff = (x, z) => x < 20 ? 0 : x < 30 ? 3 * (x - 20) : 30;
            RoadSubmission trail = Straight("cliff", 0, 0, 60, 0);
            PathTerrain.Outcome c = PathTerrain.Follow(trail, 1.5, 0.2, 4.32, cliff);
            double GradeOf(RoadSubmission p) => Math.Abs(cliff(p.End.X, p.End.Z) - cliff(p.Start.X, p.Start.Z)) / Length(p);
            Check(c.LeftOut.Count > 0 && c.LeftOut.All(p => GradeOf(p) > PathTerrain.MaxGrade) && c.SteepestLeftOut > PathTerrain.MaxGrade,
                "the parts across a 300% cliff are left out: " + c.LeftOut.Count + " (" + string.Join(", ", c.LeftOut.Select(p => p.Start.X.ToString("0.0", CultureInfo.InvariantCulture) + ".." + p.End.X.ToString("0.0", CultureInfo.InvariantCulture))) + "); built "
                + string.Join(", ", c.Parts.Select(p => p.Start.X.ToString("0.0", CultureInfo.InvariantCulture) + ".." + p.End.X.ToString("0.0", CultureInfo.InvariantCulture) + " " + PathTerrain.Middle(p, 1.5, 0.2, cliff).Low.ToString("0.0", CultureInfo.InvariantCulture) + "/" + PathTerrain.Middle(p, 1.5, 0.2, cliff).High.ToString("0.0", CultureInfo.InvariantCulture))));
            Check(c.Parts.Count > 0 && c.Parts.All(p => GradeOf(p) <= PathTerrain.MaxGrade || Math.Max(PathTerrain.Middle(p, 1.5, 0.2, cliff).High, -PathTerrain.Middle(p, 1.5, 0.2, cliff).Low) < PathTerrain.ElevationLimitMetres)
                && c.Parts.Any(p => p.End.X <= 20) && c.Parts.Any(p => p.Start.X >= 30), "the level stretches on both sides of the cliff are built: " + string.Join(", ", c.Parts.Select(p => p.Start.X.ToString("0.0", CultureInfo.InvariantCulture) + ".." + p.End.X.ToString("0.0", CultureInfo.InvariantCulture))));
            Check(!PathTerrain.Follow(Straight("stair", 0, 0, 4, 0), 1.5, 0.2, 4.32, (x, z) => 1.2 * x).LeftOut.Any(), "a short stair at 120% that stands under 2 m off the slope is kept");
            return 10;
        }

        private static RoadPoint At(RoadSubmission s, double t)
        {
            double u = 1 - t;
            return new RoadPoint(u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
        }

        // The planned height (straight between each piece's end heights) where the pieces cross z.
        private static double HeightAt(IEnumerable<RoadSubmission> pieces, double z)
        {
            foreach (RoadSubmission s in pieces)
            {
                if ((s.Start.Z - z) * (s.End.Z - z) > 0) continue;
                double t = Math.Abs(s.End.Z - s.Start.Z) < 1e-9 ? 0 : (z - s.Start.Z) / (s.End.Z - s.Start.Z);
                return s.StartHeightMetres + (s.EndHeightMetres - s.StartHeightMetres) * t;
            }
            return double.NaN;
        }

        // The elevations at the outer ends of a chain of pieces (ends no other piece of the chain shares).
        private static IEnumerable<double> EndElevations(RoadSubmission[] pieces)
        {
            var uses = pieces.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e).ToDictionary(g => g.Key, g => g.Count());
            foreach (RoadSubmission s in pieces)
            {
                if (uses[s.StartEndpoint] == 1) yield return s.StartElevationMetres;
                if (uses[s.EndEndpoint] == 1) yield return s.EndElevationMetres;
            }
        }

        private static double GroundGrade(RoadSubmission s) => Math.Abs((s.EndHeightMetres - s.EndElevationMetres) - (s.StartHeightMetres - s.StartElevationMetres)) / Math.Max(1e-9, Length(s));

        private static double Grade(RoadSubmission s) => Math.Abs(s.EndHeightMetres - s.StartHeightMetres) / Math.Max(1e-9, Length(s));

        /// <summary>Davis with trees: no tree stands on a planned path, and the spots kept clear are counted.</summary>
        private static async Task<int> TreesKeepClearOfPaths()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Water, Layer.Roads, Layer.Paths, Layer.Trees }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue, RoadRetryPause = TimeSpan.Zero
            }, recorded, null, CancellationToken.None);
            PathsPlan paths = result.Plan.Paths ?? throw new Exception("davis: no paths planned: " + Reasons(result));
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("davis: no trees planned: " + Reasons(result));
            var widths = catalogue.Paths.ToDictionary(t => t.PrefabId, t => t.WidthMeters);
            foreach (RoadType t in catalogue.Types) widths[t.PrefabId] = t.WidthMeters;
            var grid = new Dictionary<(int, int), List<(double X, double Z, double R)>>();
            foreach (RoadSubmission s in paths.Network.Submissions)
            {
                double r = widths[s.PrefabId] / 2 + Trees.NetworkCorridors.ClearanceMetres - 0.3;
                foreach ((double x, double z) in Samples(s, 0.5))
                {
                    var cell = ((int)Math.Floor(x / 32), (int)Math.Floor(z / 32));
                    if (!grid.TryGetValue(cell, out var l)) grid[cell] = l = new List<(double, double, double)>();
                    l.Add((x, z, r));
                }
            }
            int onPaths = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                double x = trees.X(i), z = trees.Z(i);
                int cx = (int)Math.Floor(x / 32), cz = (int)Math.Floor(z / 32);
                bool hit = false;
                for (int dx = -1; dx <= 1 && !hit; dx++)
                    for (int dz = -1; dz <= 1 && !hit; dz++)
                        if (grid.TryGetValue((cx + dx, cz + dz), out var l)) hit = l.Any(p => (p.X - x) * (p.X - x) + (p.Z - z) * (p.Z - z) < p.R * p.R);
                if (hit) onPaths++;
            }
            ReportEntry? kept = result.Report.Layers.Single(l => l.Layer == Layer.Trees).Entries.SingleOrDefault(e => e.Feature == "Tree spots on paths");
            Console.WriteLine("  davis trees: " + trees.Count + " planned, " + (kept?.Count ?? 0) + " spots kept clear of paths, " + onPaths + " on a path");
            Check(onPaths == 0, "davis: no tree stands on a path: " + onPaths + " do");
            Check(kept != null && kept.Outcome == Outcome.Skipped && kept.Count > 0, "davis: the tree spots kept clear of paths are counted");
            return 2;
        }

        private static double Length(RoadSubmission s)
        {
            (double X, double Z)[] p = Samples(s, 1d);
            double l = 0;
            for (int i = 1; i < p.Length; i++) l += Math.Sqrt((p[i].X - p[i - 1].X) * (p[i].X - p[i - 1].X) + (p[i].Z - p[i - 1].Z) * (p[i].Z - p[i - 1].Z));
            return l;
        }

        // Points along a piece's cubic at about the spacing given, by its control polygon length.
        private static (double X, double Z)[] Samples(RoadSubmission s, double spacing)
        {
            double hull = Dist(s.Start, s.Control1) + Dist(s.Control1, s.Control2) + Dist(s.Control2, s.End);
            int n = Math.Max(2, (int)Math.Ceiling(hull / spacing));
            var points = new (double, double)[n + 1];
            for (int i = 0; i <= n; i++)
            {
                double t = i / (double)n, u = 1 - t;
                double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
                points[i] = (a * s.Start.X + b * s.Control1.X + c * s.Control2.X + d * s.End.X, a * s.Start.Z + b * s.Control1.Z + c * s.Control2.Z + d * s.End.Z);
            }
            return points;
        }

        private static double RoadsFinishLength(RoadSubmission s)
        {
            var p = Samples(s, 1d);
            double l = 0;
            for (int i = 1; i < p.Length; i++) l += Math.Sqrt((p[i].X - p[i - 1].X) * (p[i].X - p[i - 1].X) + (p[i].Z - p[i - 1].Z) * (p[i].Z - p[i - 1].Z));
            return l;
        }

        private static double Dist(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        internal static ReportEntry Entry(LayerReport report, string sourceId) =>
            report.Entries.Single(e => e.Feature.StartsWith("path " + sourceId + " ", StringComparison.Ordinal));

        private static string Reasons(ImportResult result) =>
            string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries.Where(e => e.Outcome == Outcome.Skipped).Select(e => l.Layer + ": " + e.Feature + ": " + e.Reason)));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
