using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Cul-de-sacs Layer through the plan seam: road ends OpenStreetMap marks as turning circles
    /// or turning loops get one of the game's cul-de-sac objects, sized, after the roads are built.
    /// </summary>
    internal static class CulDeSacsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await CulDeSacsNeedTheRoadsLayer();
            checks += TurningPlacesAttachToRoadEnds();
            checks += NotPlacedCulDeSacsAreSkippedWithTheReason();
            checks += ARefusedSizeSkipsBiggerOnesThatWouldOverlapToo();
            checks += await Davis();
            checks += await RoadsFromMapTilesCarryNoTurningCircles();
            Console.WriteLine("Cul-de-sac tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> CulDeSacsNeedTheRoadsLayer()
        {
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.CulDeSacs }, TestPlaces.Davis.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, new NoSourceData(), null, CancellationToken.None);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.CulDeSacs);
            Check(result.Plan.CulDeSacs == null, "without roads there are no cul-de-sacs to place");
            Check(layer.Skipped == 1 && layer.Entries.Single().Reason.Contains("Roads Layer"), "cul-de-sacs without the Roads Layer are skipped with a reason: "
                + string.Join("; ", layer.Entries.Select(e => e.Reason)));
            List<Layer> order = ImportPlan.ApplyOrder.ToList();
            Check(order.IndexOf(Layer.Roads) < order.IndexOf(Layer.CulDeSacs) && order.IndexOf(Layer.CulDeSacs) < order.IndexOf(Layer.RoadNames),
                "cul-de-sacs are placed after every road pass and before road names: " + string.Join(", ", ImportPlan.ApplyOrder));
            return 3;
        }

        // Main Street (a) runs from W (-200,0) through J (0,0) to E (200,0). Oak Court (b) leaves J
        // north and ends at N (0,150); Elm Court (c) leaves J south and ends at S (0,-150). Pine
        // Court (d) leaves E north and ends at P (200,80).
        private static int TurningPlacesAttachToRoadEnds()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -200, 0, "J", 0, 0), Piece("a", "Main Street", "J", 0, 0, "E", 200, 0),
                Piece("b", "Oak Court", "J", 0, 0, "N", 0, 150),
                Piece("c", "Elm Court", "J", 0, 0, "S", 0, -150),
                Piece("d", "Pine Court", "E", 200, 0, "P", 200, 80)
            });
            var sources = new[]
            {
                // Mapped on Oak Court's end node, with a mapped diameter of 30 m.
                Source(1, TurningPlaceKind.Circle, 0, 150, 30d, "b"),
                // Mapped 10 m before Elm Court's end (the clean-up shortened it): still its end.
                Source(2, TurningPlaceKind.Circle, 0, -140, null, "c"),
                // A turning loop on Pine Court's end, and a circle on the same end: the loop wins.
                Source(3, TurningPlaceKind.Circle, 200, 80, null, "d"),
                Source(4, TurningPlaceKind.Loop, 200, 81, null, "d"),
                // Mid-way along Main Street: the road carries on, so no road end.
                Source(5, TurningPlaceKind.Circle, 100, 0, null, "a"),
                // On a road the Detail level left out.
                Source(6, TurningPlaceKind.Circle, -100, 50, null),
                // Outside the map.
                Source(7, TurningPlaceKind.Circle, 9000, 0, null, "a")
            };
            var report = new List<ReportEntry>();
            CulDeSacsPlan plan = CulDeSacsLayer.Attach(roads, sources, null, 1d, 14336d, report);

            PlannedCulDeSac oak = plan.CulDeSacs.Single(c => c.Endpoint == "N");
            Check(oak.Kind == TurningPlaceKind.Circle && oak.Source == "osm:node:1" && Math.Abs(oak.RadiusMetres - 15d) < 1e-9 && oak.Size == CulDeSacSize.Large,
                "a mapped 30 m turning circle is a Large one of radius 15 m: " + oak.Size + " " + oak.RadiusMetres);
            Check(oak.PrefabCandidates()[0] == "CulDeSacLarge01", "a turning circle is the game's asphalt cul-de-sac: " + string.Join(", ", oak.PrefabCandidates()));
            PlannedCulDeSac elm = plan.CulDeSacs.Single(c => c.Endpoint == "S");
            Check(elm.Source == "osm:node:2" && elm.Size == CulDeSacSize.Medium && Math.Abs(elm.RadiusMetres - 12d) < 1e-9,
                "a turning circle mapped 10 m before the road end attaches to it, at the default 12 m radius: " + elm.Size + " " + elm.RadiusMetres);
            PlannedCulDeSac pine = plan.CulDeSacs.Single(c => c.Endpoint == "P");
            Check(pine.Kind == TurningPlaceKind.Loop && pine.Source == "osm:node:4", "a turning loop wins its road end over a turning circle");
            Check(pine.PrefabCandidates().Take(2).SequenceEqual(new[] { "CulDeSacMedium02", "CulDeSacMedium03" }), "a turning loop is a cul-de-sac with an island (grass, then trees)");
            Check(plan.CulDeSacs.Count == 3 && plan.PlainDeadEnds == 1, "three road ends get a turning circle and W stays a plain dead end: " + plan.CulDeSacs.Count + ", plain " + plan.PlainDeadEnds);
            Check(report.Count(r => r.Outcome == Outcome.Built) == 1 && report.Count(r => r.Outcome == Outcome.Approximated && r.Reason.Contains("size is not mapped")) == 2,
                "a mapped size is built as mapped; an unmapped size is approximated with the reason");
            Check(Skipped(report, "Turning circle", "another turning place") == 1, "the second turning place on one road end is skipped");
            Check(Skipped(report, "Turning circle", "carries on past it") == 1, "a turning circle mid-way along a road is skipped");
            Check(Skipped(report, "Turning circle", "Detail level") == 1, "a turning circle on a road left out is skipped as such");
            Check(Skipped(report, "Turning circle", "outside the map") == 1, "a turning circle outside the map is skipped");

            var again = new List<ReportEntry>();
            CulDeSacsPlan second = CulDeSacsLayer.Attach(roads, sources.Reverse(), null, 1d, 14336d, again);
            Check(second.CulDeSacs.Select(c => c.Endpoint + c.Source + c.Size).SequenceEqual(plan.CulDeSacs.Select(c => c.Endpoint + c.Source + c.Size))
                && again.Select(Text).SequenceEqual(report.Select(Text)), "attaching is deterministic whatever the source order");

            var half = new List<ReportEntry>();
            CulDeSacsPlan small = CulDeSacsLayer.Attach(roads, sources, null, 0.5d, 14336d, half);
            Check(small.CulDeSacs.Single(c => c.Endpoint == "N").Size == CulDeSacSize.Large, "at 50% scale the 30 m turning circle stays the game's Large one: road widths do not shrink with the scale (ticket 180)");
            return 13;
        }

        private static int NotPlacedCulDeSacsAreSkippedWithTheReason()
        {
            RoadsPlan roads = new RoadsPlan(new[] { Piece("a", "Main Street", "W", -200, 0, "J", 0, 0), Piece("b", "Oak Court", "J", 0, 0, "N", 0, 150), Piece("c", "Elm", "J", 0, 0, "E", 100, 0) });
            var entries = new List<ReportEntry>();
            CulDeSacsPlan plan = CulDeSacsLayer.Attach(roads, new[] { Source(1, TurningPlaceKind.Circle, 0, 150, null, "b") }, null, 1d, 14336d, entries);
            var report = new ImportReport(new[] { new LayerReport(Layer.CulDeSacs, entries) });
            ImportReport after = report.WithCulDeSacsApplied(plan, new Dictionary<PlannedCulDeSac, string> { { plan.CulDeSacs[0], "not placed: the game refused it (overlap existing)" } });
            LayerReport layer = after.Layers.Single();
            Check(layer.Skipped == 1 && layer.Approximated == 0 && layer.Entries[0].Reason.Contains("refused") && layer.Entries[0].Reason.Contains("plain dead end"),
                "a cul-de-sac the game refused is skipped with the reason, leaving a plain dead end: " + layer.Entries[0].Reason);
            Check(layer.Notes.Any(n => n.StartsWith("1 cul-de-sacs not placed", StringComparison.Ordinal)), "a note counts the cul-de-sacs not placed: " + string.Join("; ", layer.Notes));
            return 2;
        }

        // Island radii as the 1.6.4f1 game reports them do not matter here, only their order.
        private static readonly Dictionary<string, float> Islands = new Dictionary<string, float>
        {
            { "CulDeSacSmall01", 8f }, { "CulDeSacMedium01", 11f }, { "CulDeSacLarge01", 14f }
        };

        // San Diego and Davis, 2026-11-14: 27 cul-de-sacs placed Small after Medium overlapped, none
        // ever placed Large after Small overlapped; 40 such Large tries were wasted.
        private static int ARefusedSizeSkipsBiggerOnesThatWouldOverlapToo()
        {
            string[] candidates = { "CulDeSacMedium01", "CulDeSacSmall01", "CulDeSacLarge01" };
            Check(NodeObjectRetry.NextCandidate(candidates, 0, overlapped: true, Islands) == 1, "after Medium overlaps, Small (smaller) is still tried");
            Check(NodeObjectRetry.NextCandidate(candidates, 1, overlapped: true, Islands) == -1, "after Small overlaps, Large (bigger) is not tried");
            Check(NodeObjectRetry.NextCandidate(candidates, 1, overlapped: false, Islands) == 2, "after Small is refused for another reason, Large is still tried");
            string[] loop = { "CulDeSacMedium02", "CulDeSacMedium03", "CulDeSacSmall02" };
            Check(NodeObjectRetry.NextCandidate(loop, 0, overlapped: true, new Dictionary<string, float>()) == 1, "with no island size known, the next candidate is tried");
            Check(NodeObjectRetry.NextCandidate(candidates, 2, overlapped: false, Islands) == -1, "after the last candidate there is none");
            return 5;
        }

        private static async Task<int> Davis()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await Plan(place, recorded);
            ImportResult again = await Plan(place, recorded);
            CulDeSacsPlan plan = result.Plan.CulDeSacs ?? throw new Exception("Davis cul-de-sacs were not planned");
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.CulDeSacs);
            int sources = result.Plan.Roads!.TurningSources.Count;
            string counts = "Davis cul-de-sacs: " + plan.Count(TurningPlaceKind.Circle) + " circles, " + plan.Count(TurningPlaceKind.Loop) + " loops, "
                + plan.PlainDeadEnds + " plain dead ends, " + sources + " mapped; report " + layer.Built + " built, " + layer.Approximated + " approximated, " + layer.Skipped + " skipped ("
                + string.Join("; ", layer.Entries.Where(e => e.Outcome == Outcome.Skipped).Select(e => e.Count + " " + e.Feature + ": " + e.Reason)) + ")";
            Console.WriteLine("  " + counts);
            Check(sources > 300, "Davis maps more than 300 turning circles on its streets: " + counts);
            Check(plan.CulDeSacs.Count > 0.8 * sources, "most of Davis's mapped turning circles land on a planned road end: " + counts);
            Check(plan.CulDeSacs.Count + layer.Entries.Where(e => e.Outcome == Outcome.Skipped).Sum(e => e.Count) == sources,
                "every mapped turning place is planned or skipped with a reason: " + counts);
            Check(layer.Notes.Any(n => n.Contains(plan.Count(TurningPlaceKind.Circle) + " turning circles")), "the report note counts the turning circles: " + string.Join("; ", layer.Notes));
            Check(plan.CulDeSacs.All(c => result.Plan.Roads.Submissions.Count(s => s.StartEndpoint == c.Endpoint || s.EndEndpoint == c.Endpoint) == 1),
                "every cul-de-sac sits on a road end that one planned road reaches");
            Check(plan.CulDeSacs.Select(c => c.Endpoint).Distinct().Count() == plan.CulDeSacs.Count, "one cul-de-sac per road end");
            Check(plan.CulDeSacs.Select(c => c.Endpoint + c.Source + c.Size).SequenceEqual(again.Plan.CulDeSacs!.CulDeSacs.Select(c => c.Endpoint + c.Source + c.Size))
                && string.Join("\n", layer.Entries.Select(Text)) == string.Join("\n", again.Report.Layers.Single(l => l.Layer == Layer.CulDeSacs).Entries.Select(Text)),
                "planning Davis twice gives the same cul-de-sacs and report");
            // In-game checks: two residential cul-de-sacs (see cul-de-sacs.md in the notes).
            foreach (PlannedCulDeSac c in plan.CulDeSacs.Where(c => KnownCulDeSacs.Contains(c.Source))) Console.WriteLine("  in-game check: " + c.Feature + " at " + c.Position);
            Check(KnownCulDeSacs.All(k => plan.CulDeSacs.Any(c => c.Source == k)), "the two in-game check cul-de-sacs are planned");
            return 8;
        }

        // Two residential turning circles in Davis, for the in-game check: Balsam Place
        // (38.56288,-121.71722) and Mono Place (38.54648,-121.71178), each mapped on the end node of its street.
        private static readonly string[] KnownCulDeSacs = { "osm:node:95719817", "osm:node:95715700" };

        private static async Task<int> RoadsFromMapTilesCarryNoTurningCircles()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.CulDeSacs }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                ForceRoadSource = RoadSource.MapTiles,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.CulDeSacs);
            Check(result.Plan.Roads != null && result.Plan.CulDeSacs == null, "roads from map tiles plan no cul-de-sacs");
            Check(layer.Entries.Count == 1 && layer.Skipped == 1 && layer.Entries[0].Reason.Contains("map tiles"), "the report says the map tiles carry no turning circles");
            return 2;
        }

        private static Task<ImportResult> Plan(TestPlace place, ISourceData recorded) =>
            ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.CulDeSacs }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue()
            }, recorded, null, CancellationToken.None);

        private static int Skipped(IEnumerable<ReportEntry> report, string feature, string reason) =>
            report.Where(r => r.Outcome == Outcome.Skipped && r.Feature == feature && r.Reason.Contains(reason)).Sum(r => r.Count);

        private static string Text(ReportEntry e) => e.Outcome + "|" + e.Feature + "|" + e.Reason + "|" + e.Count;

        private static RoadSubmission Piece(string way, string name, string from, double x1, double z1, string to, double x2, double z2) =>
            new RoadSubmission("road osm:way:" + way + " " + name, "osm:way:" + way, way + from + to, "prefab", from, to,
                new RoadPoint(x1, z1), new RoadPoint(x1 + (x2 - x1) / 3, z1 + (z2 - z1) / 3), new RoadPoint(x1 + 2 * (x2 - x1) / 3, z1 + 2 * (z2 - z1) / 3), new RoadPoint(x2, z2), name);

        private static TurningPlaceSource Source(long id, TurningPlaceKind kind, double x, double z, double? diameter, params string[] ways) =>
            new TurningPlaceSource("osm:node:" + id.ToString(CultureInfo.InvariantCulture), kind, new RoadPoint(x, z), ways.Select(w => "osm:way:" + w), diameter);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class NoSourceData : ISourceData
        {
            public Task<SourceResponse> FetchAsync(WorldEngine.Core.Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                Task.FromResult(SourceResponse.Failed(null, "network unreachable"));
        }
    }
}
