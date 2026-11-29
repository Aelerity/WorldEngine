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
    /// Forced placement, through the plan seam and the report. A road is reported forced only when
    /// the pre-check predicted a refusal of a kind the switched-off placement errors cover and the
    /// Mod then built it; refused roads are skipped with the game's reason; nothing too short to
    /// build is ever handed over. Today the pre-check predicts only lengths, and a road too short
    /// for CS2 is left out, so a recorded place has no forced road at all.
    /// </summary>
    internal static class ForcedPlacementTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += APredictedRefusalThatIsBuiltIsReportedForced();
            checks += APredictedRefusalTheGameStillRefusesIsSkippedWithTheGamesReason();
            checks += TheRefusalReasonIsNotRepeated();
            checks += await PlaceHasNoForcedRoadAndNothingTooShort(TestPlaces.Davis);
            checks += await PlaceHasNoForcedRoadAndNothingTooShort(TestPlaces.SanFrancisco);
            Console.WriteLine("Forced placement tests: PASS (" + checks + " checks)");
            return checks;
        }

        // Two roads; the second carries a predicted refusal, as a future overlap or slope
        // prediction would set it.
        private static (RoadsPlan Plan, LayerReport Report, RoadSubmission Predicted) Planned()
        {
            var a = new RoadSubmission("road osm:way:1 (primary)", "osm:way:1", "p1", "RoadPrefab:Medium Road", "n1", "n2",
                new RoadPoint(0, 0), new RoadPoint(30, 0), new RoadPoint(60, 0), new RoadPoint(90, 0));
            var b = new RoadSubmission("road osm:way:2 (primary)", "osm:way:2", "p2", "RoadPrefab:Medium Road", "n2", "n3",
                new RoadPoint(90, 0), new RoadPoint(90, 30), new RoadPoint(90, 60), new RoadPoint(90, 90), predictedRefusal: "steeper than the road type allows");
            var report = new LayerReport(Layer.Roads, new[] { new ReportEntry(Outcome.Built, a.Feature, string.Empty), new ReportEntry(Outcome.Built, b.Feature, string.Empty) });
            return (new RoadsPlan(new[] { a, b }), report, b);
        }

        private static int APredictedRefusalThatIsBuiltIsReportedForced()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission predicted) = Planned();
            ImportReport applied = new ImportReport(new[] { planned }).WithRoadsRefused(plan, Array.Empty<RoadRefusal>());
            LayerReport roads = applied.Layers.Single(l => l.Layer == Layer.Roads);
            ReportEntry forced = roads.Entries.Single(e => e.Feature == predicted.Feature);
            Check(forced.Outcome == Outcome.Forced, "the built road is reported forced, not " + forced.Outcome);
            Check(forced.Reason.Contains(predicted.PredictedRefusal!), "the forced road carries the pre-check's reason: " + forced.Reason);
            Check(roads.Forced == 1, "the Roads Layer counts one forced road (" + roads.Forced + ")");
            Check(applied.ToText().Contains("1 forced"), "the report text shows the forced count");
            return 4;
        }

        private static int APredictedRefusalTheGameStillRefusesIsSkippedWithTheGamesReason()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission predicted) = Planned();
            ImportReport applied = new ImportReport(new[] { planned })
                .WithRoadsRefused(plan, new[] { new RoadRefusal(predicted, "the game refused it: invalid shape") });
            LayerReport roads = applied.Layers.Single(l => l.Layer == Layer.Roads);
            ReportEntry entry = roads.Entries.Single(e => e.Feature == predicted.Feature);
            Check(entry.Outcome == Outcome.Skipped && entry.Reason.Contains("invalid shape"), "the refused road is skipped with the game's reason: " + entry.Outcome + " " + entry.Reason);
            Check(roads.Forced == 0, "nothing is forced (" + roads.Forced + ")");
            return 2;
        }

        // Review m8: the Mod's reason already says the game refused it; the report does not say it twice.
        private static int TheRefusalReasonIsNotRepeated()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission predicted) = Planned();
            ReportEntry entry = new ImportReport(new[] { planned })
                .WithRoadsRefused(plan, new[] { new RoadRefusal(predicted, "the game refused it: tight curve") })
                .Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature == predicted.Feature);
            Check(entry.Reason == "the game refused it: tight curve", "the reason reads once: " + entry.Reason);
            return 1;
        }

        /// <summary>
        /// A recorded place at "Main roads", every road reported built by the Mod: nothing is
        /// predicted to be refused, so nothing is reported forced; no submission is shorter than
        /// CS2 can build, and every piece left out for that has a reason.
        /// </summary>
        private static async Task<int> PlaceHasNoForcedRoadAndNothingTooShort(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await ImportPlanner.PlanAsync(RoadsLayerTests.RoadsRequest(place), recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(place.Name + " roads were not planned");

            Check(plan.Submissions.All(s => s.PredictedRefusal == null), place.Name + ": no road is handed over with a predicted refusal");
            LayerReport roads = result.Report.WithRoadsRefused(plan, Array.Empty<RoadRefusal>()).Layers.Single(l => l.Layer == Layer.Roads);
            Check(roads.Forced == 0, place.Name + ": no road is reported forced (" + roads.Forced + "): "
                + string.Join("; ", roads.Entries.Where(e => e.Outcome == Outcome.Forced).Take(5).Select(e => e.Feature + ": " + e.Reason)));
            int checks = 2 + RoadsCleanupTests.NoSubmissionIsShorterThanItsMinimum(plan, RoadsLayerTests.FixtureCatalogue());
            int leftOut = roads.Entries.Count(e => e.Reason.Contains("left out rather than forced"));
            Check(leftOut > 0, place.Name + ": some roads had a piece too short for CS2 left out, with the reason (" + leftOut + ")");
            Console.WriteLine(place.Name + " forced placement: 0 forced, " + leftOut + " roads with a too-short piece left out, " + plan.TunnelsPlanned + " tunnels lowered, " + plan.TunnelsSkipped + " left out, "
                + plan.Submissions.Count.ToString(CultureInfo.InvariantCulture) + " submissions");
            return checks + 1;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Forced placement check failed: " + what);
        }
    }
}
