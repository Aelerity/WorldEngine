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
    /// Crosswalks (ticket #80) through the Traffic control Layer: per approach to a junction the
    /// game's crosswalk stays where OpenStreetMap maps a crossing and is removed where it maps none.
    /// </summary>
    internal static class CrosswalksTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += CrossingTagsAreRead();
            checks += ApproachesKeepOrLoseTheirCrosswalk();
            checks += AlleyJunctionsLoseUnmappedCrosswalks();
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam })
                checks += await Place(place);
            Console.WriteLine("Crosswalk tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int CrossingTagsAreRead()
        {
            CrossingMarking? Of(params string[] kv)
            {
                var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < kv.Length; i += 2) tags[kv[i]] = kv[i + 1];
                return CrossingSource.Classify(tags);
            }
            Check(Of("highway", "crossing", "crossing", "marked") == CrossingMarking.Marked, "crossing=marked is a marked crossing");
            Check(Of("highway", "crossing", "crossing", "zebra") == CrossingMarking.Marked, "crossing=zebra is marked");
            Check(Of("highway", "crossing", "crossing", "uncontrolled") == CrossingMarking.Marked, "crossing=uncontrolled is marked");
            Check(Of("highway", "crossing", "crossing", "traffic_signals") == CrossingMarking.Marked, "a signalled crossing is marked");
            Check(Of("highway", "crossing") == CrossingMarking.Marked, "a crossing with no crossing tag is taken as marked");
            Check(Of("highway", "crossing", "crossing", "unmarked") == CrossingMarking.Unmarked, "crossing=unmarked has no marking");
            Check(Of("highway", "crossing", "crossing", "marked", "crossing:markings", "no") == CrossingMarking.Unmarked, "crossing:markings=no wins: no marking");
            Check(Of("highway", "crossing", "crossing", "unmarked", "crossing:markings", "zebra") == CrossingMarking.Marked, "crossing:markings=zebra wins: marked");
            Check(Of("crossing", "no") == CrossingMarking.NoCrossing, "crossing=no says there is none");
            Check(Of("highway", "traffic_signals", "crossing", "traffic_signals") == CrossingMarking.Marked, "signals with a crossing on the same node carry a crossing");
            Check(Of("highway", "traffic_signals") == null, "plain signals are no crossing");
            Check(Of("railway", "level_crossing", "crossing", "uncontrolled") == null, "a railway level crossing is not a pedestrian crossing");
            Check(Of("highway", "stop") == null, "a stop sign is no crossing");
            return 13;
        }

        // Main Street (a) runs west to east through J (0,0), K (200,0), M (300,0, two pieces only)
        // and E (400,0); Oak (b) crosses at J, Elm (c) at K, Pine (f) at E.
        private static int ApproachesKeepOrLoseTheirCrosswalk()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -200, 0, "J", 0, 0), Piece("a", "Main Street", "J", 0, 0, "K", 200, 0),
                Piece("a", "Main Street", "K", 200, 0, "M", 300, 0), Piece("a", "Main Street", "M", 300, 0, "E", 400, 0),
                Piece("b", "Oak Avenue", "S", 0, -100, "J", 0, 0), Piece("b", "Oak Avenue", "J", 0, 0, "N", 0, 100),
                Piece("c", "Elm Street", "K1", 200, -100, "K", 200, 0), Piece("c", "Elm Street", "K", 200, 0, "K2", 200, 100),
                Piece("f", "Pine Street", "E1", 400, -100, "E", 400, 0), Piece("f", "Pine Street", "E", 400, 0, "E2", 400, 100)
            });
            var sources = new[]
            {
                // J: a marked crossing 10 m west on Main, an unmarked one 12 m south on Oak, and a
                // marked one north on a carriageway the plan merged away.
                Source(1, CrossingMarking.Marked, -10, 0, "a"),
                Source(2, CrossingMarking.Unmarked, 0, -12, "b"),
                Source(3, CrossingMarking.Marked, 2, 10, "gone"),
                // E: the map says there is no crossing north on Pine.
                Source(4, CrossingMarking.NoCrossing, 400, 8, "f"),
                // Between junctions: a marked crossing at the two-piece node M, one with no node near
                // it, an unmarked one.
                Source(5, CrossingMarking.Marked, 302, 0, "a"),
                Source(6, CrossingMarking.Marked, 100, 0, "a"),
                Source(7, CrossingMarking.Unmarked, 130, 0, "a"),
                // On a road the Detail level left out, and outside the map.
                Source(8, CrossingMarking.Marked, 50, 50),
                Source(9, CrossingMarking.Marked, 9000, 0, "a")
            };
            var report = new List<ReportEntry>();
            CrosswalkPlan plan = CrosswalkLayer.Attach(roads, sources, 1d, 14336d, report);

            CrosswalkChange? At(string endpoint, string piece) => plan.Approaches.SingleOrDefault(c => c.Endpoint == endpoint && c.ApproachPiece == piece)?.Change;
            Check(At("J", "aWJ") == CrosswalkChange.Keep, "a marked crossing on the approach keeps its crosswalk: " + Describe(plan));
            Check(At("J", "bSJ") == CrosswalkChange.Remove, "an unmarked crossing has no crosswalk: " + Describe(plan));
            Check(At("J", "bJN") == CrosswalkChange.Keep, "a crossing on a merged carriageway belongs to the approach beside it: " + Describe(plan));
            Check(At("J", "aJK") == CrosswalkChange.Remove, "an approach without a crossing loses its crosswalk where another approach has one: " + Describe(plan));
            Check(At("E", "fEE2") == CrosswalkChange.Remove, "crossing=no removes the crosswalk: " + Describe(plan));
            Check(At("E", "aME") == null && At("E", "fE1E") == null, "approaches of a junction with no mapped crossing keep the game's default: " + Describe(plan));
            Check(plan.Approaches.All(c => c.Endpoint != "K"), "a junction with no crossing data is left to the game");
            Check(plan.NotMappedApproaches == 4 + 2 && plan.JunctionsNotMapped == 1, "not mapped: K's four approaches and two of E's: " + plan.NotMappedApproaches + " approaches, " + plan.JunctionsNotMapped + " junctions");
            CrosswalkChange? mid = plan.Approaches.SingleOrDefault(c => c.Endpoint == "M")?.Change;
            Check(mid == CrosswalkChange.Add && plan.Approaches.Single(c => c.Endpoint == "M").MidBlock, "a marked crossing between junctions gets the game's crosswalk at the road node beside it: " + Describe(plan));
            Check(Skipped(report, "only at a road node") == 1, "a mid-block crossing without a road node near it is skipped with the reason: " + Texts(report));
            Check(Skipped(report, "Detail level") == 1 && Skipped(report, "outside the map") == 1, "crossings on roads left out or outside the map are skipped: " + Texts(report));
            Check(report.Count(e => e.Outcome == Outcome.Built && e.Feature.StartsWith("crosswalks at", StringComparison.Ordinal)) == 2, "J and E each end as one built entry: " + Texts(report));
            Check(report.Any(e => e.Outcome == Outcome.Skipped && e.Feature == CrosswalkLayer.Feature && e.Reason.Contains("not mapped") && e.Count == 1), "the junction with no crossing data is reported as not mapped: " + Texts(report));
            Check(report.Any(e => e.Feature.Contains("osm:node:7") || (e.Reason.Contains("unmarked") && e.Count == 1)), "the unmarked crossing between junctions is accounted for: " + Texts(report));

            // The Mod could not remove the crosswalk on Oak's south approach, nor add the one at M.
            var traffic = new TrafficControlPlan(Array.Empty<PlannedJunctionControl>(), 4, null, plan);
            PlannedCrosswalk south = plan.Approaches.Single(c => c.ApproachPiece == "bSJ"), atM = plan.Approaches.Single(c => c.Endpoint == "M");
            ImportReport after = new ImportReport(new[] { new LayerReport(Layer.TrafficControl, report) }).WithTrafficControlApplied(traffic, new Dictionary<PlannedJunctionControl, string>(),
                crosswalksNotApplied: new Dictionary<PlannedCrosswalk, string> { { south, "not applied: the game kept its crosswalk" }, { atM, "not applied: no road node there" } });
            LayerReport applied = after.Layers.Single();
            Check(applied.Entries.Single(e => e.Feature == south.Feature) is ReportEntry j && j.Outcome == Outcome.Approximated && j.Reason.Contains("1 of 4") && j.Reason.Contains("kept its crosswalk"),
                "a junction with an approach the Mod could not set is approximated with the reason: " + Texts(applied.Entries));
            Check(applied.Entries.Single(e => e.Feature == atM.Feature).Outcome == Outcome.Skipped, "a mid-block crosswalk the Mod could not add is skipped");
            Check(applied.Notes.Any(n => n.StartsWith("2 crosswalks not applied", StringComparison.Ordinal)), "a note counts the crosswalks not applied: " + string.Join("; ", applied.Notes));

            var again = new List<ReportEntry>();
            CrosswalkPlan second = CrosswalkLayer.Attach(roads, sources.Reverse(), 1d, 14336d, again);
            Check(Describe(plan) == Describe(second) && Texts(report) == Texts(again), "attaching crossings is deterministic whatever the source order");
            return 18;
        }

        // The owner, 2026-11-14: "Alleys connected to streets should not have crosswalks unless that road
        // specifically has a crosswalk". Main Street (a) meets the alley (s) at A, the alley (t) at B
        // where a marked crossing is mapped on the alley, and Oak (b) at C with no crossing data.
        private static int AlleyJunctionsLoseUnmappedCrosswalks()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -200, 0, "A", 0, 0), Piece("a", "Main Street", "A", 0, 0, "B", 200, 0),
                Piece("a", "Main Street", "B", 200, 0, "C", 400, 0), Piece("a", "Main Street", "C", 400, 0, "E", 600, 0),
                Piece("s", "", "A", 0, 0, "S1", 0, 60),
                Piece("t", "", "B", 200, 0, "T1", 200, 60),
                Piece("b", "Oak Avenue", "C1", 400, -100, "C", 400, 0), Piece("b", "Oak Avenue", "C", 400, 0, "C2", 400, 100)
            });
            var sources = new[] { Source(1, CrossingMarking.Marked, 200, 8, "t") };
            var report = new List<ReportEntry>();
            CrosswalkPlan plan = CrosswalkLayer.Attach(roads, sources, 1d, 14336d, report, new[] { "osm:way:s", "osm:way:t" });

            CrosswalkChange? At(string endpoint, string piece) => plan.Approaches.SingleOrDefault(c => c.Endpoint == endpoint && c.ApproachPiece == piece)?.Change;
            Check(At("A", "aWA") == CrosswalkChange.Remove && At("A", "aAB") == CrosswalkChange.Remove && At("A", "sAS1") == CrosswalkChange.Remove,
                "where an alley meets a street with no crossing mapped, no approach keeps the game's crosswalk: " + Describe(plan));
            Check(At("B", "tBT1") == CrosswalkChange.Keep, "an alley with a mapped crossing keeps it: " + Describe(plan));
            Check(At("B", "aAB") == CrosswalkChange.Remove && At("B", "aBC") == CrosswalkChange.Remove, "the street approaches without a crossing lose theirs: " + Describe(plan));
            Check(plan.Approaches.All(c => c.Endpoint != "C"), "a junction of streets with no crossing data is still left to the game");
            Check(plan.NotMappedApproaches == 4 && plan.JunctionsNotMapped == 1, "only C is not mapped: " + plan.NotMappedApproaches + " approaches, " + plan.JunctionsNotMapped + " junctions");
            Check(report.Count(e => e.Feature == CrosswalkLayer.AlleyFeature) == 1 && report.Single(e => e.Feature == CrosswalkLayer.AlleyFeature).Count == 1,
                "alley junctions are counted in one report entry: " + Texts(report));
            Check(plan.Approaches.Where(c => c.Endpoint == "A").All(c => c.Feature == CrosswalkLayer.AlleyFeature), "their approaches carry that entry's feature");
            return 7;
        }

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
            CrosswalkPlan crosswalks = traffic.Crosswalks;
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.TrafficControl);
            Console.WriteLine("  " + place.Name + " crossings: " + roads.CrossingSources.Count + " mapped on road nodes ("
                + string.Join(", ", roads.CrossingSources.GroupBy(s => s.Marking).OrderBy(g => g.Key).Select(g => g.Count() + " " + g.Key)) + ", "
                + roads.CrossingSources.Count(s => s.Detail.Length != 0) + " from crossing ways)");
            Console.WriteLine("  " + place.Name + " " + layer.Notes.Single(n => n.StartsWith("Crosswalks:", StringComparison.Ordinal)));
            foreach (ReportEntry e in layer.Entries.Where(e => CrosswalkLayer.IsCrosswalkEntry(e) && e.Count > 1)) Console.WriteLine("    " + e.Outcome + " " + e.Count + ": " + e.Reason);

            int checks = 0;
            if (place == TestPlaces.Davis)
            {
                // To look at in the game: 3rd Street / I Street (38.54531,-121.73701) keeps the marked crossing on one
                // approach, its three unmarked ones lose theirs; 2nd Street / F Street (38.54344,-121.74000) keeps three.
                CrosswalkChange[] Changes(string endpoint) => crosswalks.Approaches.Where(a => a.Endpoint == endpoint).Select(a => a.Change).ToArray();
                CrosswalkChange[] thirdAndI = Changes("osm:node:95709168:family:road"), secondAndF = Changes("osm:node:95714191:family:road");
                Check(thirdAndI.Length == 4 && thirdAndI.Count(c => c == CrosswalkChange.Keep) == 1, "Davis 3rd Street / I Street keeps one crosswalk of four: " + string.Join(", ", thirdAndI));
                Check(secondAndF.Length == 4 && secondAndF.Count(c => c == CrosswalkChange.Keep) == 3, "Davis 2nd Street / F Street keeps three crosswalks of four: " + string.Join(", ", secondAndF));
                checks += 2;
            }            // Every road end at a junction is kept, removed or not mapped.
            int arms = roads.Submissions.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e, StringComparer.Ordinal).Where(g => g.Count() >= 3).Sum(g => g.Count());
            int junctionEnds = crosswalks.Approaches.Count(a => !a.MidBlock);
            Check(junctionEnds + crosswalks.NotMappedApproaches == arms, place.Name + ": every junction approach is kept, removed or not mapped (" + junctionEnds + " + " + crosswalks.NotMappedApproaches + " of " + arms + ")");
            Check(roads.CrossingSources.Count > 100 && crosswalks.Count(CrosswalkChange.Keep) > 50, place.Name + " has mapped crossings that keep their crosswalk: " + CrosswalkLayer.NoteText(crosswalks));
            return checks + 2;
        }

        internal static string Describe(CrosswalkPlan plan) => string.Join("; ", plan.Approaches.Select(c => c.Endpoint + "/" + c.ApproachPiece + " " + c.Change));

        private static int Skipped(IEnumerable<ReportEntry> report, string reason) =>
            report.Where(r => r.Outcome == Outcome.Skipped && r.Reason.Contains(reason)).Sum(r => r.Count);

        private static string Texts(IEnumerable<ReportEntry> report) => string.Join("; ", report.Select(e => e.Outcome + "|" + e.Feature + "|" + e.Reason + "|" + e.Count));

        private static RoadSubmission Piece(string way, string name, string from, double x1, double z1, string to, double x2, double z2) =>
            new RoadSubmission("road osm:way:" + way + " " + name, "osm:way:" + way, way + from + to, "prefab", from, to,
                new RoadPoint(x1, z1), new RoadPoint(x1 + (x2 - x1) / 3, z1 + (z2 - z1) / 3), new RoadPoint(x1 + 2 * (x2 - x1) / 3, z1 + 2 * (z2 - z1) / 3), new RoadPoint(x2, z2), name);

        private static CrossingSource Source(long id, CrossingMarking marking, double x, double z, params string[] ways) =>
            new CrossingSource("osm:node:" + id.ToString(CultureInfo.InvariantCulture), marking, new RoadPoint(x, z), ways.Select(w => "osm:way:" + w));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
