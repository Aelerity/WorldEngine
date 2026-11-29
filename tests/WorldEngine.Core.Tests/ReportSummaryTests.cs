using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The short report the panel shows: each Layer's counts and only the first few entries of
    /// each outcome; the saved file keeps the whole report.
    /// </summary>
    internal static class ReportSummaryTests
    {
        private static int _checks;

        public static int Run()
        {
            _checks = 0;
            ListsTheFirstEntriesOfEachOutcomeAndCountsTheRest();
            ASmallReportIsShownWhole();
            ThePlayerSummaryOfAFullImportFitsInEightLines();
            ThePlayerSummaryOfAStoppedImportSaysWhatWasNotBuilt();
            DavisCountsAsMissingOnlyWhatWasWantedAndNotBuilt();
            Console.WriteLine("Report summary tests: PASS (" + _checks + ")");
            return _checks;
        }

        private static void ListsTheFirstEntriesOfEachOutcomeAndCountsTheRest()
        {
            var entries = Enumerable.Range(1, 500).Select(i => new ReportEntry(Outcome.Built, "road " + i, string.Empty))
                .Concat(Enumerable.Range(1, 10).Select(i => new ReportEntry(Outcome.Skipped, "road s" + i, "in water")))
                .Concat(new[] { new ReportEntry(Outcome.Approximated, "road a1", "narrower type", 4) });
            var report = new ImportReport(new[]
            {
                new LayerReport(Layer.Roads, entries),
                new LayerReport(Layer.Trees, new[] { new ReportEntry(Outcome.Built, "trees", string.Empty, 1200) })
            });

            string summary = report.ToSummaryText(3);
            string[] lines = summary.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            Check(lines[0] == "Roads: 500 built, 4 approximated, 0 forced, 10 skipped", "the Layer line keeps the full counts: " + lines[0]);
            Check(lines.Contains("  Built road 1") && lines.Contains("  Built road 3") && !lines.Contains("  Built road 4"), "only the first three built entries are listed");
            Check(lines.Contains("  ... and 497 more Built entries (see the saved report)"), "the left-out built entries are counted");
            Check(lines.Contains("  Skipped road s3: in water") && !lines.Contains("  Skipped road s4: in water"), "only the first three skipped entries are listed");
            Check(lines.Contains("  ... and 7 more Skipped entries (see the saved report)"), "the left-out skipped entries are counted");
            Check(lines.Contains("  Approximated road a1 (4): narrower type") && !summary.Contains("more Approximated"), "an outcome with few entries is listed whole");
            Check(lines.Contains("Trees: 1200 built, 0 approximated, 0 forced, 0 skipped"), "every Layer has its line");
            Check(summary.Length < 1000, "the summary of a 511-entry report stays short (" + summary.Length + " characters)");
        }

        private static void ASmallReportIsShownWhole()
        {
            var report = new ImportReport(new[]
            {
                new LayerReport(Layer.Water, new[] { new ReportEntry(Outcome.Built, "lake", string.Empty), new ReportEntry(Outcome.Skipped, "pond", "too small") })
            });
            Check(report.ToSummaryText(3) == report.ToText(), "a report with few entries reads the same as the full report");
        }

        private static LayerReport Counts(Layer layer, int built, int approximated = 0, int forced = 0, int skipped = 0)
        {
            var entries = new System.Collections.Generic.List<ReportEntry>();
            if (built > 0) entries.Add(new ReportEntry(Outcome.Built, layer + " built", string.Empty, built));
            if (approximated > 0) entries.Add(new ReportEntry(Outcome.Approximated, layer + " approximated", "narrower type", approximated));
            if (forced > 0) entries.Add(new ReportEntry(Outcome.Forced, layer + " forced", "invalid shape", forced));
            if (skipped > 0) entries.Add(new ReportEntry(Outcome.Skipped, layer + " skipped", "the game refused it: invalid shape", skipped));
            return new LayerReport(layer, entries);
        }

        private static LayerReport Davis(Layer layer, int built, int approximated, int forced, params (int Count, string Reason)[] skipped)
        {
            var entries = new System.Collections.Generic.List<ReportEntry>();
            if (built > 0) entries.Add(new ReportEntry(Outcome.Built, layer + " built", string.Empty, built));
            if (approximated > 0) entries.Add(new ReportEntry(Outcome.Approximated, layer + " approximated", "narrower type", approximated));
            if (forced > 0) entries.Add(new ReportEntry(Outcome.Forced, layer + " forced", "built although the game refused it: invalid shape", forced));
            entries.AddRange(skipped.Select(s => new ReportEntry(Outcome.Skipped, layer + " skipped", s.Reason, s.Count)));
            return new LayerReport(layer, entries);
        }

        /// <summary>
        /// In-game finding 1 (build afe44201): the Import report of Davis at Streets, 100%, every Layer
        /// (2026-11-28 20:07), condensed: each Layer's real counts and its real Skipped reasons, a few
        /// small reasons folded into a larger one of the same kind. Missing counts only what the game
        /// refused, what failed and what could not be built; roads outside the map, left out by the
        /// Detail level, merged into a junction, pools, kept-clear tree spots and the like are not.
        /// </summary>
        private static void DavisCountsAsMissingOnlyWhatWasWantedAndNotBuilt()
        {
            const string detail = " ways not included at Detail level Streets; included from Everything";
            var report = new ImportReport(new[]
            {
                Davis(Layer.Terrain, 2, 0, 0),
                Davis(Layer.Water, 7, 17, 0, (1454, "swimming pools are left to the player"), (55, "each smaller than the 1.5 ha CS2 water needs to hold a lake"),
                    (49, "too small to show in CS2"), (25, "intermittent: dry for part of the year"), (13, "runs in a tunnel or culvert"), (1, "no sea within the map area")),
                Davis(Layer.Roads, 1494, 1312, 103,
                    (5237, "5237 ways: footways, cycleways, paths and steps are not roads; they belong to the paths Layer"),
                    (1367, "1367" + detail), (789, "789" + detail), (883, "883" + detail),
                    (14, "14 ways: platforms, busways, raceways and other highway features that are not public roads for cars"),
                    (12, "12 ways: drawn as areas, not as road centre lines"), (2, "2 roads lie entirely outside the map"),
                    (2, "the tunnel was left out at Detail level Streets. It is included from Everything. The tunnel's mapped ends are at 38.545120, -121.740168 and 38.545100, -121.740287"),
                    (31, "a 15.3 m piece between two junctions closer together than the game allows was merged into one junction"),
                    (97, "a piece's end moved 2.2 m onto a merged junction; a 15.4 m piece between two junctions closer together than the game allows was merged into one junction"),
                    // Refused by the game (5).
                    (3, "the game produced no road from it"),
                    (1, "the short service road only serves a dead end, and the game refused all its previews for a folded or overlapping outline"),
                    (1, "the game refused it: invalid shape, overlap existing; this stretch would run at the same height as road osm:way:1075475989 2nd Street (tertiary) outside a planned junction"),
                    // Could not be built (13).
                    (4, "a 7.8 m dead end piece is shorter than the game's minimum of 16.3 m for Alley (reaching the minimum of 16.3 m for Alley would add more than 8.0 m)"),
                    (3, "a 11.8 m dead end piece is shorter than the game's minimum of 16.3 m for Alley (the extension would overlap or leave too little clearance to another road, track or path)"),
                    (3, "a 12.1 m piece between two junctions is shorter than CS2 can build (16.3 m for Small Road, and no narrower road type fits), so it was left out rather than forced"),
                    (3, "a piece's end moved 4.2 m onto a merged junction; a 10.5 m piece between two junctions is shorter than CS2 can build (16.3 m for Alley Oneway, and no narrower road type fits), so it was left out rather than forced")),
                Davis(Layer.RoadNames, 1378, 523, 0, (619, "shown without a name, instead of one of the game's random street names"),
                    (8, "not found in the game's streets after the roads were built")),
                Davis(Layer.TrafficControl, 514, 451, 0,
                    (1263, "no crossing mapped at the junction: the game's own crosswalks stay (not mapped)"), (264, "a crossing on a road the Detail level leaves out"),
                    (159, "on roads the Detail level leaves out"), (24, "outside the map"),
                    (114, "a marked crossing between junctions: the game draws a crosswalk there only at a road node joining two pieces, and the plan has none within 10 m (the road is not split for it)"),
                    (81, "not used: a U-turn restriction; CS2 has no U-turn ban of its own (its left-turn ban would ban the left turns too)"),
                    (36, "not applied: no road node was found there after the roads were built (the game refused or moved the roads meeting there)"),
                    (5, "not applied: the game built no junction there (2 roads meet at the node)"),
                    (15, "not applied: no single built road leaves the junction toward the approach (best match 1.00)")),
                Davis(Layer.CulDeSacs, 0, 410, 0, (21, "no planned road end within 25 m along its road (the road carries on past it, or its end was left out)"),
                    (10, "on roads the Detail level leaves out"),
                    (3, "not placed: the game refused it (invalid shape, overlap existing) (tried CulDeSacMedium01, CulDeSacSmall01; not tried CulDeSacLarge01); the road end stays a plain dead end"),
                    (2, "not placed: the game refused it (overlap existing) (tried CulDeSacMedium01, CulDeSacSmall01; not tried CulDeSacLarge01); the road end stays a plain dead end")),
                Davis(Layer.Trees, 149633, 0, 0, (7698, "kept clear of roads"), (3441, "kept clear of paths"), (1743, "kept clear of water"), (284, "kept clear of rail"), (1, "kept clear of roundabouts")),
                Davis(Layer.Ground, 2789809, 0, 0, (609935, "29.89 km² left to the game's own grass (no paint)"),
                    (170061, "8.33 km² of tree cover that is no wood is left to the game's own grass (no forest floor)"),
                    (28421, "1.39 km² left to the game's own rock and dirt (the game draws rock by slope and height; no paint slot holds rock) (no paint)"),
                    (17875, "the sea, lakes, rivers and canals are not painted")),
                Davis(Layer.Roundabouts, 12, 7, 0, (8, "on roads the Detail level leaves out")),
                Davis(Layer.Rail, 14, 21, 9, (1, "1 railway=platform features are not tracks (stations, stops and platforms are not built)"),
                    (2, "a crossover track is left out at this Detail level (Everything builds it)")),
                Davis(Layer.NaturalResources, 0, 198952, 0, (1, "the USGS mineral records list no oil-bearing deposit within the map (they do not record oil fields): none placed")),
                Davis(Layer.Paths, 1302, 1058, 212, (915, "915 ways: the game draws crossings at the road junctions"), (757, "757 ways: the roads carry their own sidewalks"),
                    (492, "492 ways: not included at Detail level Streets; included from Everything"),
                    (376, "runs inside the width of road osm:way:346375390 Cannery Loop (residential) (the road's own sidewalk)"),
                    // Refused by the game (32).
                    (10, "the game refused it: invalid shape, overlap existing, overlap existing (on a road or junction next to it)"),
                    (9, "the game produced no road from it"),
                    (13, "the game refused it: an error without a type, invalid shape, overlap existing, steep slope"),
                    // Could not be built (93).
                    (72, "a dead-end piece shorter than the game's shortest path"), (13, "no piece of it could be planned"),
                    (8, "runs on the outline of road osm:way:391814427 J Street (tertiary) (the road's own sidewalk); a dead-end piece shorter than the game's shortest path")),
                Davis(Layer.OutsideConnections, 9, 0, 0, (1, "no outside connection: its border end lies beside the wider railway osm:way:170970729 Martinez Subdivision (rail), which has one, and the two would overlap there (the game refuses one); it ends at the edge")),
                Davis(Layer.RoadUpgrades, 313, 226, 0),
                Davis(Layer.Climate, 0, 1, 0),
            });
            Check(report.Layers.Select(l => l.Skipped).SequenceEqual(new[] { 0, 1597, 8452, 627, 1961, 36, 13167, 826292, 8, 3, 1, 2665, 1, 0, 0 }),
                "Davis: the fixture keeps the report's Skipped counts: " + string.Join(", ", report.Layers.Select(l => l.Skipped)));
            var lines = PanelTexts.SummaryLines(report);
            Check(lines.SequenceEqual(new[]
            {
                "Built in full: Terrain, Water, Trees, Ground paint, Roundabouts, Natural resources, Outside connections, Road upgrades, Climate",
                "Roads: 2806 built, 103 rough, 18 missing",
                "Road names: 1901 built, 0 rough, 8 missing",
                "Traffic lights and signs: 965 built, 0 rough, 56 missing",
                "Turning circles: 410 built, 0 rough, 5 missing",
                "Rail: 35 built, 9 rough",
                "Paths: 2360 built, 212 rough, 125 missing",
            }), "Davis: missing is only what was wanted and not built:\n" + string.Join("\n", lines));
            Check(report.ToText().Contains("Roads: 1494 built, 1312 approximated, 103 forced, 8452 skipped"), "Davis: the Import report keeps every Skipped entry");

            // Trees count spots, not trees: a failed download is one entry for many trees, so the Layer says only built and rough.
            var trees = new ImportReport(new[]
            {
                Davis(Layer.Trees, 5000, 0, 0, (7698, "kept clear of roads"),
                    (1, "the ESA WorldCover download failed, so only parks and orchards got trees (timeout)")),
            });
            Check(PanelTexts.SummaryLines(trees).SequenceEqual(new[] { "Trees: 5000 built, 0 rough" }),
                "trees: a failed download makes its own line with no missing count: " + string.Join(" / ", PanelTexts.SummaryLines(trees)));
            Check(PanelTexts.SummaryLines(new ImportReport(new[] { Davis(Layer.Trees, 5000, 0, 0, (7698, "kept clear of roads")) }))
                .SequenceEqual(new[] { "Built in full: Trees" }), "trees: kept-clear spots are by design");
        }

        /// <summary>Ticket #86: the finished screen's summary, per Layer built, rough (Forced) and missing (Skipped), in at most eight lines.</summary>
        private static void ThePlayerSummaryOfAFullImportFitsInEightLines()
        {
            var report = new ImportReport(new[]
            {
                Counts(Layer.Roads, 1200, forced: 40, skipped: 12),
                Counts(Layer.Terrain, 1),
                Counts(Layer.Water, 3, approximated: 1),
                Counts(Layer.RoadNames, 300, skipped: 5),
                Counts(Layer.TrafficControl, 50, skipped: 2),
                Counts(Layer.CulDeSacs, 0),
                Counts(Layer.Trees, 52000, skipped: 300),
                Counts(Layer.Ground, 10),
                Counts(Layer.Roundabouts, 0),
                Counts(Layer.Rail, 0, skipped: 30),
                Counts(Layer.NaturalResources, 4),
                Counts(Layer.Paths, 400, forced: 8),
                Counts(Layer.OutsideConnections, 6, skipped: 1),
                Counts(Layer.RoadUpgrades, 100, skipped: 3),
                Counts(Layer.Climate, 0, approximated: 1),
            });
            var lines = PanelTexts.SummaryLines(report);
            Check(lines.SequenceEqual(new[]
            {
                "Built in full: Terrain, Water, Ground paint, Natural resources, Climate",
                "Roads: 1200 built, 40 rough, 12 missing",
                "Road names: 300 built, 0 rough, 5 missing",
                "Traffic lights and signs: 50 built, 0 rough, 2 missing",
                "Trees: 52000 built, 0 rough",
                "Also rough or missing: Paths, Outside connections, Road upgrades (see the report)",
                "Not built: Rail",
                "None in this area: Turning circles, Roundabouts",
            }), "player summary: eight lines, Layers in panel order, Forced read as rough and approximated as built:\n" + string.Join("\n", lines));
            Check(lines.All(l => l.All(c => c < 128)), "player summary: ASCII only");
            Check(!string.Join("\n", lines).ToLowerInvariant().Contains("forced") && report.ToText().Contains("Roads: 1200 built, 0 approximated, 40 forced, 12 skipped"),
                "player summary: the player reads rough; the Import report keeps Forced");

            var small = new ImportReport(new[] { Counts(Layer.Roads, 90, forced: 3), Counts(Layer.Terrain, 1) });
            Check(PanelTexts.SummaryLines(small).SequenceEqual(new[] { "Built in full: Terrain", "Roads: 90 built, 3 rough" }),
                "player summary: a small Import lists what it has: " + string.Join(" / ", PanelTexts.SummaryLines(small)));
        }

        /// <summary>Ticket #86: a stopped Import's report marks the Layers it did not reach as skipped; the summary names them not built.</summary>
        private static void ThePlayerSummaryOfAStoppedImportSaysWhatWasNotBuilt()
        {
            var report = new ImportReport(new[]
            {
                Counts(Layer.Terrain, 1),
                Counts(Layer.Roads, 700, forced: 10, skipped: 4),
                Counts(Layer.Trees, 4000),
                Counts(Layer.Climate, 0, approximated: 1),
            })
                .WithLayerNotApplied(Layer.Trees, "the Import was cancelled before this Layer was applied")
                .WithLayerNotApplied(Layer.Climate, "the Import was cancelled before this Layer was applied");
            Check(PanelTexts.SummaryLines(report).SequenceEqual(new[] { "Built in full: Terrain", "Roads: 700 built, 10 rough, 4 missing", "Not built: Trees, Climate" }),
                "stopped summary: what was built and what was not: " + string.Join(" / ", PanelTexts.SummaryLines(report)));
        }

        private static void Check(bool ok, string name)
        {
            _checks++;
            if (!ok) throw new InvalidOperationException("FAIL  " + name);
            Console.WriteLine("PASS  " + name);
        }
    }
}
