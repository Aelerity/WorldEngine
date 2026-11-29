using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// What the first San Francisco Import in the game (2026-11-12) refused, through the plan seam:
    /// no planned piece reaches beyond the playable area (the game refused them as "exceeds city
    /// limits" / "not on border"), roads there are cut just inside it and reported, and the main roads
    /// cut there are listed for outside connections; pieces stacked with too little height between
    /// them for the game are listed and reported on the upper road; the road catalogue carries the
    /// height ranges the clearance comes from.
    /// </summary>
    internal static class GradeSeparationTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await ARoadOverTheMapEdgeIsCutJustInside();
            checks += CatalogueKeepsHeightRanges();
            checks += await PlaceStaysInsideAndReportsStacks(TestPlaces.SanFrancisco, "San Francisco", DetailLevel.Streets);
            checks += await PlaceStaysInsideAndReportsStacks(TestPlaces.SanFrancisco, "San Francisco", DetailLevel.MainRoads);
            checks += await PlaceStaysInsideAndReportsStacks(TestPlaces.Innsbruck, "Innsbruck", DetailLevel.Streets);
            checks += await PlaceStaysInsideAndReportsStacks(TestPlaces.Innsbruck, "Innsbruck", DetailLevel.MainRoads);
            Console.WriteLine("Grade separation tests: PASS (" + checks + " checks)");
            return checks;
        }

        /// <summary>
        /// A primary road runs from the map centre 1400 m east, past the edge of the 2000 m map. It is
        /// cut its width plus the margin inside the edge, reported approximated "cut at the map edge",
        /// and its cut end is listed as a main road's map-edge end.
        /// </summary>
        private static async Task<int> ARoadOverTheMapEdgeIsCutJustInside()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, -200).Node(2, 0, 0).Node(3, 0, 200).Node(4, 1400, 0)
                .Way(10, "primary", 2, 4)
                .Way(20, "primary", 1, 2, 3);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            RoadSubmission[] road = plan!.Submissions.Where(s => s.SourceId == "osm:way:10").ToArray();
            Check(road.Length > 0, "the part inside the map is planned");
            double reach = road.SelectMany(s => Enumerable.Range(0, 17).Select(k => RoadPiecesTests.At(s, k / 16d))).Max(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Z)));
            Check(reach < 1000 - 2 && reach > 1000 - 40, "the road ends just inside the 1000 m edge, at " + reach.ToString("0.0", CultureInfo.InvariantCulture) + " m");
            Check(road.SelectMany(s => s.RetryParts).All(p => Math.Abs(p.End.X) <= reach + 0.01 && Math.Abs(p.Start.X) <= reach + 0.01), "its retry parts stay inside too");
            ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:10 ", StringComparison.Ordinal));
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains(RoadsReport.MapEdgeReason), "the road is reported cut at the map edge: " + entry.Outcome + " " + entry.Reason);
            Check(plan.MapEdgeEnds.Count == 1 && plan.MapEdgeEnds[0].MainRoad && plan.MapEdgeEnds[0].Highway == "primary" && plan.MapEdgeEnds[0].SourceId == "osm:way:10",
                "the cut end is listed as a main road's map-edge end: " + string.Join(", ", plan.MapEdgeEnds.Select(e => e.Feature + " " + e.Position)));
            Check(road.Any(s => s.EndEndpoint == plan.MapEdgeEnds[0].Endpoint || s.StartEndpoint == plan.MapEdgeEnds[0].Endpoint), "the listed end is the road's cut end");
            ReportEntry street = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:20 ", StringComparison.Ordinal));
            Check(street.Outcome == Outcome.Built, "the road inside the map is untouched: " + street.Outcome + " " + street.Reason);
            return 7;
        }

        private static int CatalogueKeepsHeightRanges()
        {
            var type = new RoadType("RoadPrefab:Test", 12, 1, 1, false, false, true, false, 0, 0, 0, 0, 0, new HeightRange(-0.5, 6.25), new HeightRange(-2.75, 3));
            RoadCatalogue read = RoadCatalogue.Parse(new RoadCatalogue("1.6.4f1", new[] { type }).ToText());
            RoadType t = read.Types.Single();
            Check(t.GroundHeight.HasValue && t.GroundHeight.Value.Min == -0.5 && t.GroundHeight.Value.Max == 6.25
                && t.ElevatedHeight.HasValue && t.ElevatedHeight.Value.Min == -2.75 && t.ElevatedHeight.Value.Max == 3, "the height ranges survive the file");
            // Older exports lack the fields: unknown, as '?'.
            RoadType old = RoadsLayerTests.FixtureCatalogue().Types.First();
            Check(!old.GroundHeight.HasValue && !old.ElevatedHeight.HasValue, "an export without height ranges reads them as unknown");
            return 2;
        }

        private static async Task<int> PlaceStaysInsideAndReportsStacks(TestPlace place, string name, DetailLevel detail)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = detail
            };
            var timer = Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            timer.Stop();
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(name + " roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            var widths = catalogue.Types.ToDictionary(t => t.PrefabId, t => t.WidthMeters, StringComparer.Ordinal);
            double half = place.MapSizeMetres / 2;

            // Nothing beyond the playable area, retry parts included (outline: centre line plus half the width).
            var beyond = plan.Submissions.Concat(plan.Submissions.SelectMany(s => s.RetryParts))
                .Where(s => Enumerable.Range(0, 33).Select(k => RoadPiecesTests.At(s, k / 32d)).Any(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Z)) + widths[s.PrefabId] / 2 > half)).ToArray();
            Check(beyond.Length == 0, name + " " + detail + ": " + beyond.Length + " planned pieces reach beyond the playable area, e.g. " + string.Join(", ", beyond.Take(3).Select(s => s.Feature + " " + s)));
            int cut = report.Entries.Count(e => e.Reason.Contains(RoadsReport.MapEdgeReason));
            Check(cut > 0 && plan.MapEdgeEnds.Count > 0, name + " " + detail + ": roads are cut at the map edge (" + cut + ") with their ends listed (" + plan.MapEdgeEnds.Count + ")");
            var ends = new HashSet<string>(plan.Submissions.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            Check(plan.MapEdgeEnds.All(e => ends.Contains(e.Endpoint)), name + " " + detail + ": every listed map-edge end is a planned road end");

            // Stacked pieces: each listed pair is short of its clearance, and its upper road says so.
            var entries = report.Entries.GroupBy(e => e.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            Check(plan.ClearanceConflicts.All(c => c.GapMetres > 0 && c.GapMetres < c.ClearanceMetres && c.Upper.Level > 0), name + " " + detail + ": each listed stack is short of its clearance");
            var unreported = plan.ClearanceConflicts.Where(c => !entries.TryGetValue(c.Upper.Feature, out ReportEntry? e) || e.Outcome == Outcome.Skipped
                || !(e.Reason.Contains(RoadsReport.StackedNote + " ") || e.Reason.Contains("over " + c.Lower.Feature + ","))).ToArray();
            Check(unreported.Length == 0, name + " " + detail + ": every stacked road says so in its report entry; not: " + string.Join(", ", unreported.Take(3).Select(c => c.Upper.Feature)));

            // Every planned road has exactly one report entry.
            int features = plan.Submissions.Select(s => s.Feature).Distinct(StringComparer.Ordinal).Count(f => !entries.ContainsKey(f));
            Check(features == 0, name + " " + detail + ": " + features + " planned roads have no report entry");
            Check(report.Entries.Where(e => e.Feature.StartsWith("road ", StringComparison.Ordinal)).GroupBy(e => e.Feature, StringComparer.Ordinal).All(g => g.Count() == 1),
                name + " " + detail + ": each road has one report entry");
            Check(timer.Elapsed.TotalSeconds < 60, name + " " + detail + ": planned in under a minute (" + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");

            Console.WriteLine(name + " " + detail + ": bridges " + plan.BridgesPlanned + " planned, " + plan.BridgesSkipped + " left out; tunnels " + plan.TunnelsPlanned + " planned, "
                + plan.TunnelsSkipped + " left out; " + cut + " roads cut at the map edge (" + plan.MapEdgeEnds.Count(e => e.MainRoad) + " main-road ends of " + plan.MapEdgeEnds.Count + "); "
                + plan.ClearanceConflicts.Count + " stacked pairs short of clearance on " + plan.ClearanceConflicts.Select(c => c.Upper.Feature).Distinct().Count() + " roads; "
                + report.Entries.Count(e => e.Reason.Contains(RoadsReport.SeaReason)) + " roads cut in the sea; planned in " + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            return 8;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Grade separation check failed: " + what);
        }
    }
}
