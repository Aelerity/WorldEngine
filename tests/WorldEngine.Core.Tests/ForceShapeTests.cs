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
    /// Forcing roads the game calls an invalid shape (docs/adr/0003-force-invalid-shape.md), through
    /// the plan seam and the report API: the Mod's second pass hands over the set-aside pieces' retry
    /// parts with the invalid-shape error switched off; a part built there that the game had flagged
    /// for its shape comes back as forced and its road is reported Forced with the reason; a part
    /// shorter than CS2 can build is never in that retry plan; every source road still ends with
    /// exactly one outcome.
    /// </summary>
    internal static class ForceShapeTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += AForcingIsAnImportRequestOptionOnByDefault();
            checks += await ASecondPassForcedPartReportsTheRoadForced();
            checks += await AForcedRoadWithARefusedPartSaysBoth();
            checks += await TheAccountingStaysExact();
            checks += await ARoadNotNamedBecauseItWasRefusedSaysWhy();
            checks += await TheRetryPlanHoldsEveryPartAtLeastItsMinimum();
            checks += await APartUnderTheFloorIsNeverInTheRetryPlan();
            checks += await PlaceRetryPlanHasNothingUnderTheFloor(TestPlaces.Davis);
            checks += await PlaceRetryPlanHasNothingUnderTheFloor(TestPlaces.SanFrancisco);
            Console.WriteLine("Force invalid shape tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int AForcingIsAnImportRequestOptionOnByDefault()
        {
            var request = new ImportRequest(38.5, -121.7, new[] { Layer.Roads }, 14336d);
            Check(request.ForceInvalidShape, "forcing invalid shapes is on unless the player turns it off");
            request.ForceInvalidShape = false;
            Check(!request.ForceInvalidShape, "the player can turn it off");
            return 2;
        }

        private static async Task<int> ASecondPassForcedPartReportsTheRoadForced()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission a, RoadSubmission _, RoadSubmission _) = await RoadRetryTests.Planned();
            Check(plan.ForceInvalidShape, "the plan carries the request's forcing option (on by default)");
            ImportReport applied = new ImportReport(new[] { planned })
                .WithRoadsRefused(plan, Array.Empty<RoadRefusal>(), new[] { new RoadForcing(a.RetryParts[1], RoadsReport.ForcedShapeReason) });
            LayerReport roads = applied.Layers.Single(l => l.Layer == Layer.Roads);
            ReportEntry entry = roads.Entries.Single(e => e.Feature == a.Feature);
            Check(entry.Outcome == Outcome.Forced, "a road with a part built in the forced pass is Forced, not " + entry.Outcome);
            Check(entry.Reason.Contains("built although the game flagged its outline as folding back on itself"), "with the reason: " + entry.Reason);
            Check(entry.Reason.Contains("1 of its 2 pieces"), "naming how many of its pieces were forced: " + entry.Reason);
            Check(roads.Forced == 1, "the Roads Layer counts one forced road (" + roads.Forced + ")");
            Check(applied.ToText().Contains("1 forced") && applied.ToText().Contains("Forced " + a.Feature), "the report text lists the forced road");
            return 5;
        }

        private static async Task<int> AForcedRoadWithARefusedPartSaysBoth()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission a, RoadSubmission _, RoadSubmission _) = await RoadRetryTests.Planned();
            ReportEntry entry = new ImportReport(new[] { planned })
                .WithRoadsRefused(plan, new[] { new RoadRefusal(a.RetryParts[2], "the game refused it: in water") },
                    new[] { new RoadForcing(a.RetryParts[0], RoadsReport.ForcedShapeReason) })
                .Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature == a.Feature);
            Check(entry.Outcome == Outcome.Forced, "forced wins over approximated: " + entry.Outcome);
            Check(entry.Reason.Contains(RoadsReport.ForcedShapeReason) && entry.Reason.Contains("1 of 3 stretches not built") && entry.Reason.Contains("in water"),
                "the reason names the forced part and the refused one: " + entry.Reason);
            return 2;
        }

        // Every source road keeps one entry and the counts add up before and after the apply result.
        private static async Task<int> TheAccountingStaysExact()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission a, RoadSubmission b, RoadSubmission c) = await RoadRetryTests.Planned();
            LayerReport after = new ImportReport(new[] { planned })
                .WithRoadsRefused(plan, new[] { new RoadRefusal(c, "the game refused it: invalid shape") },
                    new[] { new RoadForcing(a.RetryParts[1], RoadsReport.ForcedShapeReason), new RoadForcing(b, RoadsReport.ForcedShapeReason) })
                .Layers.Single(l => l.Layer == Layer.Roads);
            int Total(LayerReport r) => r.Built + r.Approximated + r.Forced + r.Skipped;
            Check(Total(after) == Total(planned), "the Roads Layer still counts " + Total(planned) + " source roads (" + Total(after) + ")");
            Check(after.Entries.Select(e => e.Feature).SequenceEqual(planned.Entries.Select(e => e.Feature)), "every road keeps its one entry, in order");
            Check(after.Forced == 1, "Main Street is one forced road although two of its pieces were forced (" + after.Forced + ")");
            ReportEntry refused = after.Entries.Single(e => e.Feature == c.Feature);
            Check(refused.Outcome == Outcome.Skipped && refused.Reason.Contains("invalid shape"), "a road still refused stays skipped with the game's reason: " + refused.Outcome + " " + refused.Reason);
            Check(after.Notes.Any(n => n.Contains("road ends")), "the note on open road ends stays: " + string.Join(" | ", after.Notes));
            LayerReport none = new ImportReport(new[] { planned }).WithRoadsRefused(plan, Array.Empty<RoadRefusal>(), Array.Empty<RoadForcing>()).Layers.Single(l => l.Layer == Layer.Roads);
            Check(none.Forced == 0 && none.Built == planned.Built, "nothing forced, nothing refused: the planned report");
            return 6;
        }

        // Review of the 2026-11-12 run: 91 "not named" lines did not say why the game refused the road.
        private static async Task<int> ARoadNotNamedBecauseItWasRefusedSaysWhy()
        {
            (RoadsPlan plan, LayerReport _, RoadSubmission a, RoadSubmission b, RoadSubmission _) = await RoadRetryTests.Planned();
            string feature = "name \"Main Street\" on road osm:way:1";
            var names = new LayerReport(Layer.RoadNames, new[] { new ReportEntry(Outcome.Built, feature, string.Empty) });
            ReportEntry gone = new ImportReport(new[] { names }).WithRoadNames(plan, Array.Empty<GameStreet>(), null,
                a.RetryParts.Select(p => new RoadRefusal(p, "the game refused it: invalid shape")).Append(new RoadRefusal(b, "the game refused it: in water")))
                .Layers.Single().Entries.Single();
            Check(gone.Outcome == Outcome.Skipped && gone.Reason.Contains("the game refused the road") && gone.Reason.Contains("invalid shape") && gone.Reason.Contains("in water"),
                "a road not named because it was refused carries the game's reasons: " + gone.Reason);
            return 1;
        }

        private static async Task<int> TheRetryPlanHoldsEveryPartAtLeastItsMinimum()
        {
            (RoadsPlan plan, LayerReport _, RoadSubmission a, RoadSubmission b, RoadSubmission _) = await RoadRetryTests.Planned();
            RetryPlan retry = RoadsRetry.SecondPass(new[] { a, b });
            Check(retry.Parts.SequenceEqual(a.RetryParts.Append(b)), "the second pass hands over a's parts and b itself, in order");
            Check(retry.NotHandedOver.Count == 0, "nothing is held back (" + retry.NotHandedOver.Count + ")");
            // Medium Road: 2 x (max(width/2, 8) + 0.16) between two junctions.
            foreach (RoadSubmission p in retry.Parts)
                Check(p.MinimumLengthMetres >= 2 * (8 + 0.16) - 1e-9 && RoadsCleanupTests.Distance(p.Start, p.End) >= p.MinimumLengthMetres,
                    "each part knows its minimum and is at least that long: " + p + " minimum " + p.MinimumLengthMetres.ToString("0.00", CultureInfo.InvariantCulture));
            return 3;
        }

        // The floor is the game's minimum: a part shorter than it would only be built by forcing,
        // and roads shorter than CS2 can physically build are never forced.
        private static async Task<int> APartUnderTheFloorIsNeverInTheRetryPlan()
        {
            (RoadsPlan plan, LayerReport _, RoadSubmission a, RoadSubmission b, RoadSubmission _) = await RoadRetryTests.Planned();
            // A floor of 55 m: b (60 m) is long enough, a's 50 m parts are not.
            RetryPlan retry = RoadsRetry.SecondPass(new[] { a, b }, s => 55d);
            Check(retry.Parts.SequenceEqual(new[] { b }), "only b is handed over: " + string.Join(", ", retry.Parts));
            Check(retry.NotHandedOver.Select(r => r.Submission).SequenceEqual(a.RetryParts), "a's parts are held back, each once");
            Check(retry.NotHandedOver.All(r => r.Reason.Contains("shorter than") && r.Reason.Contains("not forced")), "with the reason: " + retry.NotHandedOver.First().Reason);
            ReportEntry entry = new ImportReport(new[] { new LayerReport(Layer.Roads, plan.Submissions.Select(s => s.Feature).Distinct().Select(f => new ReportEntry(Outcome.Built, f, string.Empty))) })
                .WithRoadsRefused(plan, retry.NotHandedOver).Layers.Single().Entries.Single(e => e.Feature == a.Feature);
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("not forced"), "the road says why its piece was not built: " + entry.Outcome + " " + entry.Reason);
            return 4;
        }

        /// <summary>
        /// A recorded place: every planned piece and retry part carries its minimum, and the second
        /// pass for all of them (as if the game set aside every piece) holds nothing back.
        /// </summary>
        private static async Task<int> PlaceRetryPlanHasNothingUnderTheFloor(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return PlaceSuites.Skip(TestPlaces.SuiteName(place), place, "road recording");
            ImportResult result = await ImportPlanner.PlanAsync(RoadsLayerTests.RoadsRequest(place), recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(place.Name + " roads were not planned");
            Check(plan.ForceInvalidShape, place.Name + ": the plan forces invalid shapes by default");
            Check(plan.Submissions.All(s => s.MinimumLengthMetres > 0 && s.RetryParts.All(p => p.MinimumLengthMetres > 0)), place.Name + ": every piece and part carries its minimum");
            RetryPlan retry = RoadsRetry.SecondPass(plan.Submissions);
            Check(retry.NotHandedOver.Count == 0, place.Name + ": no piece or part is under its floor (" + retry.NotHandedOver.Count + ", first "
                + retry.NotHandedOver.Select(r => r.Submission + ": " + r.Reason).FirstOrDefault() + ")");
            Check(retry.Parts.Count == plan.Submissions.Sum(s => Math.Max(1, s.RetryParts.Count)), place.Name + ": every part is handed over once");
            var off = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads }, place.MapSizeMetres)
            { RoadCatalogue = RoadsLayerTests.FixtureCatalogue(), DetailLevel = DetailLevel.MainRoads, ForceInvalidShape = false };
            RoadsPlan offPlan = (await ImportPlanner.PlanAsync(off, recorded, null, CancellationToken.None)).Plan.Roads!;
            Check(!offPlan.ForceInvalidShape && offPlan.Submissions.Count == plan.Submissions.Count, place.Name + ": turning forcing off changes only the option");
            Console.WriteLine(place.Name + " force invalid shape: " + retry.Parts.Count + " second-pass parts, none under the floor");
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 5);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Force invalid shape check failed: " + what);
        }
    }
}
