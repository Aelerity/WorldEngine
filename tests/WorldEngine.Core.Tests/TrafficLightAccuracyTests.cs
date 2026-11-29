using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.OSM;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// How accurate the planned traffic lights are (ticket #80), both ways, against the signals in
    /// the recorded OpenStreetMap download read straight from its XML: every mapped junction signal
    /// ends at a lit junction or is explained, and every lit junction has a signal that belongs to it.
    /// </summary>
    internal static class TrafficLightAccuracyTests
    {
        public static async Task<int> Run()
        {
            int checks = RailCrossingSignalsAreNoJunctionLights() + SignalsOfJunctionsLeftOutStayThere();
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam })
                checks += await Place(place);
            Console.WriteLine("Traffic light accuracy tests: PASS (" + checks + " checks)");
            return checks;
        }

        // Davis East 8th Street (osm:node:9170967513): a railway level crossing's signal 28 m from a
        // junction lit that junction. Signals of a level crossing control the railway, not the junction.
        private static int RailCrossingSignalsAreNoJunctionLights()
        {
            var tags = new Dictionary<string, string>(StringComparer.Ordinal) { { "highway", "traffic_signals" }, { "traffic_signals", "level_crossing" } };
            Check(TrafficControlSource.Classify(tags, out string detail) == TrafficControlKind.OtherSignals && detail == "level_crossing",
                "traffic_signals=level_crossing is a railway crossing's signal, not a junction control");
            tags = new Dictionary<string, string>(StringComparer.Ordinal) { { "highway", "traffic_signals" }, { "railway", "level_crossing" } };
            // San Francisco osm:node:3112129883: a signalled junction that is also a tram crossing.
            Check(TrafficControlSource.Classify(tags, out _) == TrafficControlKind.TrafficSignals, "signals on a junction that is also a tram level crossing stay junction lights");
            tags = new Dictionary<string, string>(StringComparer.Ordinal) { { "highway", "traffic_signals" }, { "traffic_signals", "signal" } };
            Check(TrafficControlSource.Classify(tags, out _) == TrafficControlKind.TrafficSignals, "traffic_signals=signal is an ordinary junction signal");
            return 3;
        }

        // San Francisco Bayshore Boulevard (osm:node:767842123): a signal on a junction whose side road
        // the Detail level leaves out lit the next planned junction 20 m away. Main Street (a) runs
        // through J (0,0); Oak (b) crosses there; a signal 20 m east sits on a driveway junction not planned.
        private static int SignalsOfJunctionsLeftOutStayThere()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "W", -200, 0, "J", 0, 0), Piece("a", "J", 0, 0, "E", 200, 0),
                Piece("b", "S", 0, -100, "J", 0, 0), Piece("b", "J", 0, 0, "N", 0, 100)
            });
            var sources = new[]
            {
                new TrafficControlSource("osm:node:1", TrafficControlKind.TrafficSignals, new RoadPoint(20, 0), new[] { "osm:way:a" }, junctionLeftOut: true),
                new TrafficControlSource("osm:node:2", TrafficControlKind.TrafficSignals, new RoadPoint(-20, 0), new[] { "osm:way:a" })
            };
            var report = new List<ReportEntry>();
            TrafficControlPlan plan = TrafficControlLayer.Attach(roads, sources.Take(1), 1d, 14336d, report);
            Check(plan.Junctions.Count == 0 && report.Any(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("leaves out")),
                "a signal on a junction whose other roads are left out lights no other junction: " + string.Join("; ", report.Select(e => e.Feature + " " + e.Reason)));
            plan = TrafficControlLayer.Attach(roads, sources, 1d, 14336d, new List<ReportEntry>());
            Check(plan.Junctions.Single().Sources.SequenceEqual(new[] { "osm:node:2" }), "a stop-line signal on the approach still lights its junction");
            return 2;
        }

        private static RoadSubmission Piece(string way, string from, double x1, double z1, string to, double x2, double z2) =>
            new RoadSubmission("road osm:way:" + way, "osm:way:" + way, way + from + to, "prefab", from, to,
                new RoadPoint(x1, z1), new RoadPoint(x1 + (x2 - x1) / 3, z1 + (z2 - z1) / 3), new RoadPoint(x1 + 2 * (x2 - x1) / 3, z1 + 2 * (z2 - z1) / 3), new RoadPoint(x2, z2));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private static readonly HashSet<string> Drivable = new HashSet<string>(StringComparer.Ordinal)
        {
            "motorway", "motorway_link", "trunk", "trunk_link", "primary", "primary_link", "secondary", "secondary_link", "tertiary", "tertiary_link",
            "unclassified", "residential", "living_street", "service", "road", "busway"
        };

        private static async Task<int> Place(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.TrafficControl }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue()
            }, recorded, null, CancellationToken.None);
            RoadsPlan roads = result.Plan.Roads!;
            TrafficControlPlan traffic = result.Plan.TrafficControl!;
            Raw raw = await Read(place, recorded);
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            double half = place.MapSizeMetres / 2;
            RoadPoint At(long id) { Cs2HorizontalCoordinate p = context.RealToCS2(raw.Coordinates[id]); return new RoadPoint(p.X, p.Z); }

            // The map: junction signals (highway=traffic_signals, not crossing-only, emergency, blinker or ramp meter) on drivable roads inside the map.
            long[] signals = raw.Tags.Where(n => n.Value.TryGetValue("highway", out string? h) && h == "traffic_signals"
                    && !(n.Value.TryGetValue("traffic_signals", out string? k) && (k == "crossing" || k == "level_crossing" || k == "emergency" || k == "blinker" || k == "ramp_meter"))
                    && raw.DrivableUses.ContainsKey(n.Key))
                .Select(n => n.Key).Where(id => Math.Abs(At(id).X) <= half && Math.Abs(At(id).Z) <= half).OrderBy(id => id).ToArray();
            PlannedJunctionControl[] lit = traffic.Junctions.Where(j => j.Control == JunctionControl.TrafficLights).ToArray();
            var litBySource = lit.SelectMany(j => j.Sources.Select(s => (s, j))).ToDictionary(p => p.s, p => p.j, StringComparer.Ordinal);
            var planned = new HashSet<string>(roads.ControlSources.Where(s => s.Roads.Count > 0).Select(s => s.SourceId), StringComparer.Ordinal);
            RoadPoint[] junctions = roads.Submissions.SelectMany(s => new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) }).GroupBy(e => e.Item1, StringComparer.Ordinal)
                .Where(g => g.Count() >= 3).Select(g => g.First().Item2).ToArray();
            double Nearest(RoadPoint p) => junctions.Length == 0 ? double.MaxValue : junctions.Min(j => Distance(j, p));

            // Map -> plan: every junction signal on a planned road ends at a lit junction, or why not.
            var why = new SortedDictionary<string, List<long>>(StringComparer.Ordinal);
            void Why(string reason, long id) { if (!why.TryGetValue(reason, out var l)) why.Add(reason, l = new List<long>()); l.Add(id); }
            int signalsLit = 0;
            foreach (long id in signals)
            {
                string source = "osm:node:" + id.ToString(CultureInfo.InvariantCulture);
                if (litBySource.ContainsKey(source)) { signalsLit++; continue; }
                if (!planned.Contains(source)) { Why("on roads the Detail level leaves out", id); continue; }
                bool junctionNode = raw.DrivableUses[id] >= 3;
                bool crossing = raw.Tags[id].ContainsKey("crossing");
                double d = Nearest(At(id));
                if (lit.Any(j => Distance(j.Position, At(id)) <= TrafficControlLayer.SnapMetres)) { Why("its junction is lit by its other signals", id); continue; }
                Why((junctionNode ? "on a junction node of the map" : "between junctions of the map") + (crossing ? ", tagged as a crossing too" : "")
                    + (d > TrafficControlLayer.SnapMetres ? ", no planned junction within 35 m" : ", a planned junction within 35 m"), id);
            }

            // Plan -> map: each lit junction has a signal at it (within 12 m) or only on its approaches.
            var litWhy = new SortedDictionary<string, List<PlannedJunctionControl>>(StringComparer.Ordinal);
            foreach (PlannedJunctionControl j in lit)
            {
                long[] ids = j.Sources.Where(s => s.StartsWith("osm:node:", StringComparison.Ordinal)).Select(s => long.Parse(s.Substring(9), CultureInfo.InvariantCulture))
                    .Where(raw.Tags.ContainsKey).Where(id => raw.Tags[id].TryGetValue("highway", out string? h) && h == "traffic_signals").ToArray();
                string reason;
                if (ids.Any(id => Distance(At(id), j.Position) <= TrafficControlLayer.NearMetres)) reason = "a signal at the junction";
                else if (ids.Count(id => !raw.Tags[id].ContainsKey("crossing") && raw.DrivableUses[id] < 3) >= 2) reason = "signals on two or more of its approaches (stop-line signals)";
                else if (ids.Any(id => !raw.Tags[id].ContainsKey("crossing") && raw.DrivableUses[id] < 3)) reason = "one signal on one approach, 12-35 m away (a stop-line signal)";
                else if (ids.All(id => raw.DrivableUses[id] >= 3))
                {
                    var plannedRoads = new HashSet<string>(roads.Submissions.Select(s => s.SourceId), StringComparer.Ordinal);
                    bool merged = ids.All(id => !roads.ControlSources.Single(s => s.SourceId == "osm:node:" + id.ToString(CultureInfo.InvariantCulture)).Roads.Any(plannedRoads.Contains));
                    bool oneRoad = ids.All(id => roads.ControlSources.Single(s => s.SourceId == "osm:node:" + id.ToString(CultureInfo.InvariantCulture)).Roads.Count(plannedRoads.Contains) <= 1);
                    reason = merged ? "signals on a carriageway junction the plan merged (12-35 m away)" : oneRoad ? "only signals on a junction of the map whose other roads are left out (12-35 m away)" : "signals on a junction of planned roads the clean-up merged into this one (12-35 m away)";
                }
                else reason = "only signals that are also pedestrian crossings, 12-35 m away";
                if (!litWhy.TryGetValue(reason, out var l)) litWhy.Add(reason, l = new List<PlannedJunctionControl>());
                l.Add(j);
            }

            Console.WriteLine("  " + place.Name + " traffic lights: map " + signals.Length + " junction signal nodes, " + signalsLit + " end at a lit junction; plan " + lit.Length + " lit junctions");
            foreach (var p in why) Console.WriteLine("    map signal without lights, " + p.Value.Count + ": " + p.Key + " (e.g. " + string.Join(", ", p.Value.Take(3).Select(i => i + " " + Ll(raw, i))) + ")");
            foreach (var p in litWhy) Console.WriteLine("    lit junction, " + p.Value.Count + ": " + p.Key + (p.Key.StartsWith("a signal at", StringComparison.Ordinal) ? string.Empty
                : " (e.g. " + string.Join("; ", p.Value.Take(3).Select(j => j.Feature)) + ")"));
            int onPlanned = signals.Length - (why.TryGetValue("on roads the Detail level leaves out", out var detail) ? detail.Count : 0);
            int explained = signalsLit + (why.TryGetValue("its junction is lit by its other signals", out var others) ? others.Count : 0);
            Check(explained >= 0.85 * onPlanned, place.Name + ": mapped junction signals on planned roads end with lights (" + explained + " of " + onPlanned + ")");
            Check(lit.All(j => j.Sources.Any(s => litBySource.ContainsKey(s))), place.Name + ": every lit junction has a mapped signal of its own");
            int elsewhere = litWhy.TryGetValue("only signals on a junction of the map whose other roads are left out (12-35 m away)", out var e) ? e.Count : 0;
            Check(elsewhere <= 0.01 * lit.Length, place.Name + ": at most 1% of lit junctions take only the signal of a nearby junction the plan leaves out (" + elsewhere + " of " + lit.Length + ")");
            Check(raw.Tags.Where(t => t.Value.TryGetValue("traffic_signals", out string? k) && k == "level_crossing").All(t => !litBySource.ContainsKey("osm:node:" + t.Key)),
                place.Name + ": no junction is lit by a railway level crossing's signals");
            if (place == TestPlaces.Davis)
            {
                // East 8th Street: lit only by a level crossing's signal 28 m away before ticket #80.
                Check(!litBySource.ContainsKey("osm:node:9170967513"), "Davis East 8th Street is not lit by the level crossing signal beside it");
                // Ticket-153 preserves three pairs of separately mapped ramp landings and
                // their signals. Require both nodes at each split and the same 69 signal
                // groups counted by ticket-126, with no allowance for any other extra light.
                var split = new[]
                {
                    (Name: "Richards Boulevard", A: "12154768072,12154768075", B: "12154768074"),
                    (Name: "Mace Boulevard", A: "267384181", B: "366764612"),
                    (Name: "Russell Boulevard", A: "95707110", B: "2599137923")
                };
                foreach (var pair in split)
                {
                    PlannedJunctionControl a = SeparateLanding(pair.A);
                    PlannedJunctionControl b = SeparateLanding(pair.B);
                    Check(a.Endpoint != b.Endpoint, pair.Name + " has two distinct signalized ramp landings");
                }
                Check(lit.Length - split.Length == 69, "Davis plans 69 lit junction groups, including the three verified splits: " + lit.Length);

                PlannedJunctionControl SeparateLanding(string signalIds)
                {
                    string[] sources = signalIds.Split(',').Select(id => "osm:node:" + id).ToArray();
                    Check(litBySource.TryGetValue(sources[0], out PlannedJunctionControl? junction)
                        && junction.Sources.ToHashSet(StringComparer.Ordinal).SetEquals(sources),
                        "the ramp landing is lit by its own mapped signals: " + signalIds);
                    return junction!;
                }
            }
            return place == TestPlaces.Davis ? 15 : 4;
        }

        private static string Ll(Raw raw, long id) => raw.Coordinates[id].LatitudeDegrees.ToString("0.00000", CultureInfo.InvariantCulture) + "," + raw.Coordinates[id].LongitudeDegrees.ToString("0.00000", CultureInfo.InvariantCulture);

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private sealed class Raw
        {
            public Dictionary<long, Wgs84Coordinate> Coordinates { get; } = new Dictionary<long, Wgs84Coordinate>();
            public Dictionary<long, Dictionary<string, string>> Tags { get; } = new Dictionary<long, Dictionary<string, string>>();
            /// <summary>How many drivable ways use each node.</summary>
            public Dictionary<long, int> DrivableUses { get; } = new Dictionary<long, int>();
        }

        private static async Task<Raw> Read(TestPlace place, ISourceData recording)
        {
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            OsmTransportRequestPlan plan = new OpenStreetMapTransportProvider().Plan(context, "worldengine-roads/1");
            var raw = new Raw();
            var seenWays = new HashSet<long>();
            foreach (OsmTransportRequestSlice slice in plan.Slices)
            {
                SourceResponse response = await recording.FetchAsync(slice.Request, CancellationToken.None);
                if (!response.Succeeded) throw new Exception(place.Name + " road recording is missing");
                using (Stream stream = response.OpenRead())
                using (XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
                {
                    while (reader.Read())
                    {
                        if (reader.NodeType != XmlNodeType.Element || (reader.Name != "node" && reader.Name != "way")) continue;
                        bool node = reader.Name == "node";
                        long id = long.Parse(reader.GetAttribute("id")!, CultureInfo.InvariantCulture);
                        if (node) raw.Coordinates[id] = new Wgs84Coordinate(double.Parse(reader.GetAttribute("lat")!, CultureInfo.InvariantCulture), double.Parse(reader.GetAttribute("lon")!, CultureInfo.InvariantCulture));
                        var refs = new List<long>();
                        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                        if (!reader.IsEmptyElement)
                        {
                            int depth = reader.Depth;
                            while (reader.Read() && reader.Depth > depth)
                            {
                                if (reader.NodeType != XmlNodeType.Element) continue;
                                if (reader.Name == "nd") refs.Add(long.Parse(reader.GetAttribute("ref")!, CultureInfo.InvariantCulture));
                                else if (reader.Name == "tag") tags[reader.GetAttribute("k")!] = reader.GetAttribute("v")!;
                            }
                        }
                        if (node) { if (tags.Count != 0) raw.Tags[id] = tags; continue; }
                        if (!seenWays.Add(id) || !tags.TryGetValue("highway", out string? h) || !Drivable.Contains(h)) continue;
                        // Road segments meeting at each node: 2 for a node inside a way, 1 for a way's end.
                        for (int i = 0; i < refs.Count; i++)
                        {
                            int segments = (i > 0 ? 1 : 0) + (i < refs.Count - 1 ? 1 : 0);
                            raw.DrivableUses[refs[i]] = (raw.DrivableUses.TryGetValue(refs[i], out int n) ? n : 0) + segments;
                        }
                    }
                }
            }
            return raw;
        }
    }
}
