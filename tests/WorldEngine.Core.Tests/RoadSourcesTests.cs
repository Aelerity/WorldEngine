using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The second road source through the plan seam: OpenStreetMap (Overpass) first, the map tiles
    /// when it does not answer. The tile roads are compared with the Overpass roads of the same
    /// place: lengths by class, junctions, names, one-way roads and bridges.
    /// </summary>
    internal static class RoadSourcesTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await TilesAreNotRequestedWhenOpenStreetMapAnswers();
            checks += await OverpassFailingFallsBackToTiles();
            checks += await TheWaitForABusyServerIsShownAndCancellable();
            checks += await DavisTilesMatchOverpass();
            checks += await InnsbruckGetsRoadsFromTiles();
            checks += await PathsAndRailFromTiles(TestPlaces.Davis);
            checks += await PathsAndRailFromTiles(TestPlaces.SanFrancisco);
            Console.WriteLine("Road source tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> TilesAreNotRequestedWhenOpenStreetMapAnswers()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (recorded == null) return 0;
            var source = new FilteringSource(recorded, _ => false);
            ImportResult result = await ImportPlanner.PlanAsync(Request(TestPlaces.Davis, null), source, null, CancellationToken.None);
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(result.Plan.Roads != null && result.Plan.Roads.Source == RoadSource.OpenStreetMap, "Davis roads come from OpenStreetMap");
            Check(!source.Requests.Any(IsTile), "no map tile is requested when OpenStreetMap answers: " + source.Requests.Count(IsTile) + " tile requests");
            Check(roads.Notes.Any(n => n.StartsWith("Roads from OpenStreetMap", StringComparison.Ordinal)), "the report names OpenStreetMap as the road source: " + string.Join(" | ", roads.Notes));
            Check(roads.Built > 100, "roads from OpenStreetMap are reported built (" + roads.Built + ")");
            return 4;
        }

        private static async Task<int> OverpassFailingFallsBackToTiles()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (recorded == null) return 0;
            var source = new FilteringSource(recorded, IsOverpass);
            var steps = new ConcurrentQueue<string>();
            ImportRequest request = Request(TestPlaces.Davis, null);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, new Steps(steps), CancellationToken.None);
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("no roads from the tiles: " + string.Join("; ", roads.Entries.Select(e => e.Feature + ": " + e.Reason)));

            // The downloader does the retries and waits (ticket #115): the source is asked once.
            Check(source.Requests.Count(IsOverpass) == 1, "OpenStreetMap is asked once: " + source.Requests.Count(IsOverpass));
            Check(steps.Any(s => s.Contains("reading the roads from the map tiles")), "the progress text says the roads come from the map tiles");
            Check(plan.Source == RoadSource.MapTiles, "the roads come from the map tiles");
            Check(roads.Notes.Any(n => n.StartsWith("Roads from map tiles: the detailed road source was unavailable", StringComparison.Ordinal) && n.Contains("network unreachable")),
                "the report says the roads come from map tiles because the detailed source was unavailable, and why: " + string.Join(" | ", roads.Notes));
            ReportEntry[] roadEntries = roads.Entries.Where(e => e.Feature.StartsWith("road ", StringComparison.Ordinal)).ToArray();
            Check(roadEntries.All(e => e.Outcome != Outcome.Built), "no road from tiles is reported simply built");
            Check(roadEntries.Count(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("from map tiles")) > 100,
                "roads from tiles are approximated, saying so: " + roadEntries.Count(e => e.Outcome == Outcome.Approximated));
            Check(roadEntries.All(e => e.Feature.StartsWith("road tiles:road:", StringComparison.Ordinal)), "roads from tiles carry tile ids, not OpenStreetMap way ids");
            Check(plan.Submissions.Count > 500, "the tiles give Davis roads to build (" + plan.Submissions.Count + " pieces)");
            return 8;
        }

        private static async Task<int> TheWaitForABusyServerIsShownAndCancellable()
        {
            // Every Overpass server answers "at capacity" (HTTP 502) at once, as on 2026-11-14; the
            // downloader waits 30 s before asking a server again, and the panel says so.
            var steps = new ConcurrentQueue<string>();
            ImportRequest request = Request(TestPlaces.Davis, null);
            request.RoadRetryPause = TimeSpan.FromSeconds(30);
            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "worldengine-roadpause-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var source = new DownloadedSourceData(folder, new BusyNetwork()))
                using (var cancel = new CancellationTokenSource())
                {
                    var timer = Stopwatch.StartNew();
                    var progress = new ActionProgress(step => { steps.Enqueue(step); if (step.Contains("busy")) cancel.CancelAfter(200); });
                    bool cancelled = false;
                    try { await ImportPlanner.PlanAsync(request, source, progress, cancel.Token); }
                    catch (OperationCanceledException) { cancelled = true; }
                    string busy = steps.FirstOrDefault(s => s.Contains("busy")) ?? string.Join(" | ", steps.Distinct());
                    Check(cancelled && timer.Elapsed.TotalSeconds < 10, "a cancel during the wait for a busy server ends planning as a cancel at once (" + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
                    Check(System.Text.RegularExpressions.Regex.IsMatch(busy, @"asking (overpass-api\.de|overpass\.private\.coffee|overpass\.kumi\.systems|maps\.mail\.ru) again in \d+ s, \d+ s left of 240 s"),
                        "the panel names the server it will ask again, the wait and the time left of the 4 minutes: " + busy);
                }
            }
            finally { try { if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true); } catch (System.IO.IOException) { } }
            return 2;
        }

        private static async Task<int> DavisTilesMatchOverpass()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var timer = Stopwatch.StartNew();
            Network tiles = await Plan(TestPlaces.Davis, recorded, RoadSource.MapTiles, catalogue);
            double tileSeconds = timer.Elapsed.TotalSeconds;
            Network osm = await Plan(TestPlaces.Davis, recorded, RoadSource.OpenStreetMap, catalogue);
            Console.WriteLine("Davis Streets, tiles vs Overpass (" + tileSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s from tiles):");
            foreach (string group in osm.LengthByGroup.Keys.Union(tiles.LengthByGroup.Keys).OrderBy(g => g, StringComparer.Ordinal))
                Console.WriteLine("  " + group + ": " + Km(tiles.Length(group)) + " / " + Km(osm.Length(group)) + " km");
            Console.WriteLine("  total " + Km(tiles.Total) + " / " + Km(osm.Total) + " km; pieces " + tiles.Plan.Submissions.Count + " / " + osm.Plan.Submissions.Count
                + "; one-way " + Km(tiles.OneWay) + " / " + Km(osm.OneWay) + " km; named " + Share(tiles.Named / tiles.Total) + " / " + Share(osm.Named / osm.Total)
                + "; bridges " + tiles.Plan.BridgesPlanned + " / " + osm.Plan.BridgesPlanned + "; divided merged " + tiles.Plan.DividedRoadsMerged + " / " + osm.Plan.DividedRoadsMerged + "; largest connected " + Share(tiles.LargestComponent / tiles.Total) + " / " + Share(osm.LargestComponent / osm.Total));

            int checks = 0;
            Check(tileSeconds < 15, "planning Davis roads from tiles takes seconds (" + tileSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
            Check(Math.Abs(tiles.Total / osm.Total - 1) <= 0.10, "total road length from tiles is within 10% of Overpass: " + Km(tiles.Total) + " vs " + Km(osm.Total) + " km");
            checks += 2;
            foreach (string group in new[] { "motorway", "motorway_link", "primary", "secondary", "tertiary", "residential" })
            {
                double t = tiles.Length(group), o = osm.Length(group);
                Check(o > 1000 && Math.Abs(t / o - 1) <= 0.15, group + " length from tiles is within 15% of Overpass: " + Km(t) + " vs " + Km(o) + " km");
                checks++;
            }
            Check(Math.Abs(tiles.OneWay / osm.OneWay - 1) <= 0.15, "one-way length from tiles is within 15% of Overpass: " + Km(tiles.OneWay) + " vs " + Km(osm.OneWay) + " km");
            Check(tiles.Named / tiles.Total >= 0.9 * osm.Named / osm.Total, "named streets keep their names: " + Share(tiles.Named / tiles.Total) + " of the length named vs " + Share(osm.Named / osm.Total));
            // Every street name Overpass gives at least 500 m of road is found on the tile roads.
            var tileNames = new HashSet<string>(tiles.Plan.Submissions.Select(s => s.Name), StringComparer.Ordinal);
            // Ramp names built from signpost tags (ticket #117) are not compared: the tiles carry no signposts.
            string[] longNames = osm.Plan.Submissions.Where(s => s.Name.Length > 0 && !osm.Plan.DerivedNameSources.Contains(s.SourceId)).GroupBy(s => s.Name).Where(g => g.Sum(LengthOf) >= 500).Select(g => g.Key).ToArray();
            string[] lost = longNames.Where(n => !tileNames.Contains(n)).ToArray();
            Check(longNames.Length > 50 && lost.Length <= longNames.Length / 50, "the tiles name the long streets: " + lost.Length + " of " + longNames.Length + " missing (" + string.Join(", ", lost.Take(10)) + ")");
            Check(tiles.Plan.BridgesPlanned >= 0.7 * osm.Plan.BridgesPlanned && tiles.Plan.Submissions.Any(s => s.Level > 0),
                "bridges are raised where the tiles say bridge: " + tiles.Plan.BridgesPlanned + " vs " + osm.Plan.BridgesPlanned);
            Check(tiles.LargestComponent / tiles.Total >= osm.LargestComponent / osm.Total - 0.05,
                "the tile network is as connected as the Overpass one: " + Share(tiles.LargestComponent / tiles.Total) + " vs " + Share(osm.LargestComponent / osm.Total) + " of the length in one network");
            checks += 5;

            // Main junctions: where three or more main-road ends meet in the Overpass plan, the tile plan has a junction too.
            RoadPoint[] tileJunctions = tiles.MainJunctions.ToArray();
            RoadPoint[] osmJunctions = osm.MainJunctions.ToArray();
            int matched = osmJunctions.Count(j => tileJunctions.Any(t => Math.Abs(t.X - j.X) <= 15 && Math.Abs(t.Z - j.Z) <= 15));
            Console.WriteLine("  main junctions " + tileJunctions.Length + " / " + osmJunctions.Length + ", of which " + matched + " matched within 15 m");
            Check(osmJunctions.Length > 100 && matched >= 0.85 * osmJunctions.Length, "main-road junctions are found from tiles: " + matched + " of " + osmJunctions.Length);
            Check(tileJunctions.Length <= 1.25 * osmJunctions.Length, "tiles do not invent junctions: " + tileJunctions.Length + " vs " + osmJunctions.Length);
            checks += 2;

            // No junction between a bridge and a road it crosses: no ground piece shares an endpoint with a raised piece except at the bridge's ends.
            var raisedEnds = new HashSet<string>(tiles.Plan.Submissions.Where(s => s.Level > 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }));
            var groundEnds = tiles.Plan.Submissions.Where(s => s.Level == 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e).ToDictionary(g => g.Key, g => g.Count());
            Check(raisedEnds.Count(e => groundEnds.TryGetValue(e, out int n) && n >= 2) <= raisedEnds.Count / 4,
                "bridges from tiles meet ground roads only at their ends, not where they pass over a road");
            checks++;
            return PlaceSuites.Ran(TestPlaces.SuiteName(TestPlaces.Davis), checks);
        }

        private static async Task<int> InnsbruckGetsRoadsFromTiles()
        {
            // The place whose in-game Import got no roads on 2026-11-12 while the Overpass servers were down.
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Innsbruck);
            if (recorded == null) return 0;
            var source = new FilteringSource(recorded, IsOverpass);
            ImportRequest request = Request(TestPlaces.Innsbruck, null);
            request.RoadRetryPause = TimeSpan.Zero;
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("Innsbruck got no roads from the tiles: " + string.Join("; ", roads.Entries.Select(e => e.Feature + ": " + e.Reason)));
            Console.WriteLine("Innsbruck from tiles: " + plan.Submissions.Count + " pieces, " + roads.Approximated + " approximated, " + roads.Skipped + " skipped, bridges " + plan.BridgesPlanned + ", tunnels " + plan.TunnelsPlanned);
            Check(plan.Source == RoadSource.MapTiles && plan.Submissions.Count > 1000 && roads.Approximated > 300, "Innsbruck gets roads from the tiles when Overpass is down");
            Check(plan.Submissions.Any(s => s.Name.Length > 0) && plan.Submissions.Any(s => s.Level > 0) && plan.Submissions.Any(s => s.Level < 0),
                "Innsbruck's tile roads have names, bridges and tunnels");
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var tiles = new Network(plan, catalogue);
            Network osm = await Plan(TestPlaces.Innsbruck, recorded, RoadSource.OpenStreetMap, catalogue);
            Console.WriteLine("  total " + Km(tiles.Total) + " / " + Km(osm.Total) + " km (Overpass), pieces " + plan.Submissions.Count + " / " + osm.Plan.Submissions.Count
                + ", tunnels " + plan.TunnelsPlanned + " / " + osm.Plan.TunnelsPlanned + ", bridges " + plan.BridgesPlanned + " / " + osm.Plan.BridgesPlanned);
            Check(Math.Abs(tiles.Total / osm.Total - 1) <= 0.10, "Innsbruck road length from tiles is within 10% of Overpass: " + Km(tiles.Total) + " vs " + Km(osm.Total) + " km");
            return 3;
        }

        /// <summary>
        /// Ticket #86: when the roads come from the map tiles, the Paths and Rail Layers plan from the
        /// same tiles (footways, cycleways, steps, pedestrian streets; rail and tram; bridges and
        /// tunnels from brunnel). Lengths are compared with the Overpass plan of the same place.
        /// </summary>
        private static async Task<int> PathsAndRailFromTiles(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var timer = Stopwatch.StartNew();
            ImportResult tiles = await PlanNetworks(place, recorded, RoadSource.MapTiles);
            double tileSeconds = timer.Elapsed.TotalSeconds;
            ImportResult osm = await PlanNetworks(place, recorded, RoadSource.OpenStreetMap);
            PathsPlan tilePaths = tiles.Plan.Paths ?? throw new Exception(place.Name + ": no paths from tiles: " + Reasons(tiles, Layer.Paths));
            PathsPlan osmPaths = osm.Plan.Paths ?? throw new Exception(place.Name + ": no paths from Overpass: " + Reasons(osm, Layer.Paths));
            RailPlan tileRail = tiles.Plan.Rail ?? throw new Exception(place.Name + ": no rail from tiles: " + Reasons(tiles, Layer.Rail));
            RailPlan osmRail = osm.Plan.Rail ?? throw new Exception(place.Name + ": no rail from Overpass: " + Reasons(osm, Layer.Rail));
            LayerReport pathReport = tiles.Report.Layers.Single(l => l.Layer == Layer.Paths), railReport = tiles.Report.Layers.Single(l => l.Layer == Layer.Rail);
            LayerReport osmPathReport = osm.Report.Layers.Single(l => l.Layer == Layer.Paths), osmRailReport = osm.Report.Layers.Single(l => l.Layer == Layer.Rail);

            double tilePathKm = tilePaths.Network.Submissions.Sum(LengthOf) / 1000d, osmPathKm = osmPaths.Network.Submissions.Sum(LengthOf) / 1000d;
            double tileTrackKm = tileRail.Tracks.Submissions.Sum(LengthOf) / 1000d, osmTrackKm = osmRail.Tracks.Submissions.Sum(LengthOf) / 1000d;
            int Ways(LayerReport r, string prefix) => r.Entries.Count(e => e.Feature.StartsWith(prefix, StringComparison.Ordinal) && e.Outcome != Outcome.Skipped);
            string ByPrefab(IEnumerable<RoadSubmission> s) => string.Join(", ", s.GroupBy(x => x.PrefabId.Substring(x.PrefabId.IndexOf(':') + 1)).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key + " " + (g.Sum(LengthOf) / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " km"));
            Console.WriteLine(place.Name + " Streets, paths and rail from tiles vs Overpass (" + tileSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s from tiles):");
            Console.WriteLine("  paths: " + Ways(pathReport, "path tiles:road:") + " / " + Ways(osmPathReport, "path osm:way:") + " ways planned, "
                + tilePaths.Network.Submissions.Count + " / " + osmPaths.Network.Submissions.Count + " pieces, " + tilePathKm.ToString("0.0", CultureInfo.InvariantCulture) + " / " + osmPathKm.ToString("0.0", CultureInfo.InvariantCulture) + " km; "
                + "bridges " + tilePaths.Network.Submissions.Count(s => s.Level > 0) + " / " + osmPaths.Network.Submissions.Count(s => s.Level > 0) + ", tunnels " + tilePaths.Network.Submissions.Count(s => s.Level < 0) + " / " + osmPaths.Network.Submissions.Count(s => s.Level < 0)
                + "; joins on roads " + tilePaths.Attachments.Count + " / " + osmPaths.Attachments.Count);
            Console.WriteLine("    tiles: " + ByPrefab(tilePaths.Network.Submissions));
            Console.WriteLine("    Overpass: " + ByPrefab(osmPaths.Network.Submissions));
            Console.WriteLine("  tracks: " + Ways(railReport, "railway tiles:rail:") + " / " + Ways(osmRailReport, "railway osm:way:") + " ways planned, "
                + tileRail.Tracks.Submissions.Count + " / " + osmRail.Tracks.Submissions.Count + " pieces, " + tileTrackKm.ToString("0.0", CultureInfo.InvariantCulture) + " / " + osmTrackKm.ToString("0.0", CultureInfo.InvariantCulture) + " km; "
                + "raised " + tileRail.Tracks.Submissions.Count(s => s.Level > 0) + " / " + osmRail.Tracks.Submissions.Count(s => s.Level > 0) + ", lowered " + tileRail.Tracks.Submissions.Count(s => s.Level < 0) + " / " + osmRail.Tracks.Submissions.Count(s => s.Level < 0)
                + "; road pieces with tram tracks " + tileRail.StreetTramPieces + " / " + osmRail.StreetTramPieces);
            Console.WriteLine("    tiles: " + ByPrefab(tileRail.Tracks.Submissions));
            Console.WriteLine("    Overpass: " + ByPrefab(osmRail.Tracks.Submissions));
            foreach (var g in pathReport.Entries.Concat(railReport.Entries).Where(e => e.Count > 1 || !e.Feature.Contains("tiles:")).GroupBy(e => e.Outcome + " " + e.Feature).Take(12))
                Console.WriteLine("    " + g.Key + ": " + g.First().Reason);

            Console.WriteLine("  duplicates (tiles / Overpass): paths " + Duplicates(tilePaths.Network.Submissions) + " / " + Duplicates(osmPaths.Network.Submissions) + ", tracks " + Duplicates(tileRail.Tracks.Submissions) + " / " + Duplicates(osmRail.Tracks.Submissions) + ", roads " + Duplicates(tiles.Plan.Roads!.Submissions) + " / " + Duplicates(osm.Plan.Roads!.Submissions));
            int checks = 0;
            Check(tilePaths.Network.Source == RoadSource.MapTiles && tileRail.Tracks.SourceNote.StartsWith("Roads from map tiles", StringComparison.Ordinal), place.Name + ": paths and tracks say they come from the tiles");
            ReportEntry[] tileEntries = pathReport.Entries.Where(e => e.Feature.StartsWith("path ", StringComparison.Ordinal)).Concat(railReport.Entries.Where(e => e.Feature.StartsWith("railway ", StringComparison.Ordinal))).ToArray();
            Check(tileEntries.Length > 0 && tileEntries.All(e => e.Feature.Contains(" tiles:") && e.Outcome != Outcome.Built),
                place.Name + ": every path and track from tiles carries a tile id and none is reported simply built");
            Check(Math.Abs(tilePathKm / osmPathKm - 1) <= 0.35, place.Name + ": path length from tiles is within 35% of Overpass: " + tilePathKm.ToString("0.0", CultureInfo.InvariantCulture) + " vs " + osmPathKm.ToString("0.0", CultureInfo.InvariantCulture) + " km");
            Check(Math.Abs(tileTrackKm / osmTrackKm - 1) <= 0.25, place.Name + ": track length from tiles is within 25% of Overpass: " + tileTrackKm.ToString("0.0", CultureInfo.InvariantCulture) + " vs " + osmTrackKm.ToString("0.0", CultureInfo.InvariantCulture) + " km");
            // The finish (water and map-edge cuts) can still leave a few, as it does for Overpass (SF: 6 path pieces).
            Check(Duplicates(tilePaths.Network.Submissions) <= 0.001 * tilePaths.Network.Submissions.Count && Duplicates(tileRail.Tracks.Submissions) == 0,
                place.Name + ": no path or track from tiles is drawn twice (tile edges are stitched, repeats built once): " + Duplicates(tilePaths.Network.Submissions) + " paths, " + Duplicates(tileRail.Tracks.Submissions) + " tracks");
            Check(tilePaths.Attachments.Count >= 0.5 * osmPaths.Attachments.Count, place.Name + ": paths from tiles join the roads: " + tilePaths.Attachments.Count + " vs " + osmPaths.Attachments.Count + " joins");
            checks += 6;
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), checks);
        }

        // Pieces of one prefab whose ends and middles all lie within a metre of another's: one line drawn twice.
        private static int Duplicates(IReadOnlyList<RoadSubmission> pieces) => DuplicatesOf(pieces).Count;

        private static List<RoadSubmission> DuplicatesOf(IReadOnlyList<RoadSubmission> pieces)
        {
            RoadPoint Middle(RoadSubmission s) => new RoadPoint(0.125 * s.Start.X + 0.375 * s.Control1.X + 0.375 * s.Control2.X + 0.125 * s.End.X,
                0.125 * s.Start.Z + 0.375 * s.Control1.Z + 0.375 * s.Control2.Z + 0.125 * s.End.Z);
            bool Near(RoadPoint a, RoadPoint b) => Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Z - b.Z) <= 1;
            var byCell = pieces.GroupBy(s => (s.PrefabId, (long)Math.Floor(Middle(s).X / 2), (long)Math.Floor(Middle(s).Z / 2))).ToDictionary(g => g.Key, g => g.ToList());
            var duplicates = new List<RoadSubmission>();
            foreach (RoadSubmission s in pieces)
            {
                RoadPoint m = Middle(s);
                long cx = (long)Math.Floor(m.X / 2), cz = (long)Math.Floor(m.Z / 2);
                bool twice = false;
                for (long dx = -1; dx <= 1 && !twice; dx++)
                    for (long dz = -1; dz <= 1 && !twice; dz++)
                        if (byCell.TryGetValue((s.PrefabId, cx + dx, cz + dz), out List<RoadSubmission>? near))
                            twice = near.Any(o => !ReferenceEquals(o, s) && Near(Middle(o), m)
                                && (Near(o.Start, s.Start) && Near(o.End, s.End) || Near(o.Start, s.End) && Near(o.End, s.Start)));
                if (twice) duplicates.Add(s);
            }
            return duplicates;
        }

        private static async Task<ImportResult> PlanNetworks(TestPlace place, ISourceData recorded, RoadSource road)
        {
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.Rail, Layer.Paths }, place.MapSizeMetres)
            {
                RoadCatalogue = RailTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Streets,
                ForceRoadSource = road,
                RoadRetryPause = TimeSpan.Zero
            };
            return await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
        }

        private static string Reasons(ImportResult result, Layer layer) =>
            string.Join("; ", result.Report.Layers.Single(l => l.Layer == layer).Entries.Take(5).Select(e => e.Feature + ": " + e.Reason));

        // ---- helpers ------------------------------------------------------------------------------

        private sealed class Network
        {
            public Network(RoadsPlan plan, RoadCatalogue catalogue)
            {
                Plan = plan;
                var oneWayTypes = new HashSet<string>(catalogue.Types.Where(t => t.OneWay).Select(t => t.PrefabId), StringComparer.Ordinal);
                var parent = new Dictionary<string, string>(StringComparer.Ordinal);
                string Find(string x) { while (parent.TryGetValue(x, out string? p) && p != x) x = p; return x; }
                var componentLength = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (RoadSubmission s in plan.Submissions)
                {
                    double length = LengthOf(s);
                    string group = Group(s.Feature);
                    LengthByGroup[group] = Length(group) + length;
                    Total += length;
                    if (oneWayTypes.Contains(s.PrefabId)) OneWay += length;
                    if (s.Name.Length > 0) Named += length;
                    if (!parent.ContainsKey(s.StartEndpoint)) parent[s.StartEndpoint] = s.StartEndpoint;
                    if (!parent.ContainsKey(s.EndEndpoint)) parent[s.EndEndpoint] = s.EndEndpoint;
                    string a = Find(s.StartEndpoint), b = Find(s.EndEndpoint);
                    if (a != b) parent[a] = b;
                }
                foreach (RoadSubmission s in plan.Submissions)
                {
                    string root = Find(s.StartEndpoint);
                    componentLength[root] = (componentLength.TryGetValue(root, out double l) ? l : 0) + LengthOf(s);
                }
                LargestComponent = componentLength.Values.DefaultIfEmpty(0).Max();
                var mainEnds = plan.Submissions.Where(s => s.Level == 0 && MainGroups.Contains(Group(s.Feature)))
                    .SelectMany(s => new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                    .GroupBy(e => e.Item1);
                MainJunctions = mainEnds.Where(g => g.Count() >= 3).Select(g => g.First().Item2).ToList();
            }

            private static readonly HashSet<string> MainGroups = new HashSet<string>(StringComparer.Ordinal)
                { "motorway", "motorway_link", "trunk", "primary", "secondary", "tertiary", "other links" };

            public RoadsPlan Plan { get; }
            public Dictionary<string, double> LengthByGroup { get; } = new Dictionary<string, double>(StringComparer.Ordinal);
            public double Total { get; }
            public double OneWay { get; }
            public double Named { get; }
            public double LargestComponent { get; }
            public List<RoadPoint> MainJunctions { get; }
            public double Length(string group) => LengthByGroup.TryGetValue(group, out double l) ? l : 0;
        }

        /// <summary>The road class from a report feature "road id name (highway)": links of trunk and below are one group; streets are one group.</summary>
        private static string Group(string feature)
        {
            int open = feature.LastIndexOf('(');
            string highway = open < 0 ? string.Empty : feature.Substring(open + 1).TrimEnd(')');
            if (highway == "motorway_link") return highway;
            if (highway.EndsWith("_link", StringComparison.Ordinal)) return "other links";
            if (highway == "unclassified" || highway == "living_street" || highway == "road") return "residential";
            return highway;
        }

        private static double LengthOf(RoadSubmission s)
        {
            double length = 0;
            RoadPoint previous = s.Start;
            for (int i = 1; i <= 16; i++)
            {
                double t = i / 16d, u = 1 - t;
                double x = u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X;
                double z = u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z;
                length += Math.Sqrt((x - previous.X) * (x - previous.X) + (z - previous.Z) * (z - previous.Z));
                previous = new RoadPoint(x, z);
            }
            return length;
        }

        private static async Task<Network> Plan(TestPlace place, ISourceData recorded, RoadSource road, RoadCatalogue catalogue)
        {
            ImportRequest request = Request(place, road);
            request.RoadCatalogue = catalogue;
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(place.Name + " roads from " + road + " were not planned: "
                + string.Join("; ", result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.Select(e => e.Feature + ": " + e.Reason)));
            Check(plan.Source == road, "the roads come from the source asked for: " + plan.Source);
            return new Network(plan, catalogue);
        }

        private static ImportRequest Request(TestPlace place, RoadSource? road) =>
            new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Streets,
                // Compares the sources' junctions as mapped; common stems (ticket-124) move ramp splits on top of either.
                CommonStems = false,
                ForceRoadSource = road,
                RoadRetryPause = TimeSpan.Zero
            };

        private static bool IsOverpass(DownloadRequestSpec request) => request.Identity.Provider.ProviderId.Value == "openstreetmap";
        private static bool IsOverpass(string provider) => provider == "openstreetmap";
        private static bool IsTile(string provider) => provider == "openfreemap";

        private static string Km(double metres) => (metres / 1000d).ToString("0.0", CultureInfo.InvariantCulture);
        private static string Share(double share) => share.ToString("0.0%", CultureInfo.InvariantCulture);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        /// <summary>Records the provider of every request; fails those <c>fails</c> picks and passes the rest to <c>inner</c>.</summary>
        private sealed class FilteringSource : ISourceData
        {
            private readonly ISourceData? _inner;
            private readonly Func<DownloadRequestSpec, bool> _fails;

            public FilteringSource(ISourceData? inner, Func<DownloadRequestSpec, bool> fails) { _inner = inner; _fails = fails; }

            public ConcurrentQueue<string> Requests { get; } = new ConcurrentQueue<string>();

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                Requests.Enqueue(request.Identity.Provider.ProviderId.Value);
                return _inner == null || _fails(request)
                    ? Task.FromResult(SourceResponse.Failed(null, "network unreachable"))
                    : _inner.FetchAsync(request, token);
            }
        }

        private sealed class Steps : IProgress<string>
        {
            private readonly ConcurrentQueue<string> _steps;
            public Steps(ConcurrentQueue<string> steps) { _steps = steps; }
            public void Report(string value) => _steps.Enqueue(value);
        }

        /// <summary>Every server answers HTTP 502 at once.</summary>
        private sealed class BusyNetwork : System.Net.Http.HttpMessageHandler
        {
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadGateway) { Content = new System.Net.Http.StringContent("at capacity") });
        }

        private sealed class ActionProgress : IProgress<string>
        {
            private readonly Action<string> _action;
            public ActionProgress(Action<string> action) { _action = action; }
            public void Report(string value) => _action(value);
        }
    }
}
