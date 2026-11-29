using System;
using System.Linq;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #98: road parts the game still refuses "in water" in the forced (second) pass get one
    /// more try with that error switched off, and are reported forced instead of not built. In the
    /// in-game runs of 2026-11-13/14 nearly every part left unbuilt was refused for water alone
    /// (Mount Horeb 57 of 57, Monaco 121 of 123, San Francisco 46 of 48).
    /// </summary>
    internal static class ForceWaterTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += ForcingWaterIsAnImportRequestOptionOnByDefault();
            checks += await TheRoadsPlanCarriesTheOption();
            checks += OnlyARefusalForWaterAloneGetsTheWaterPass();
            checks += await AForcedWaterPartReportsTheRoadForced();
            Console.WriteLine("Force in water tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int ForcingWaterIsAnImportRequestOptionOnByDefault()
        {
            var request = new ImportRequest(43.0, -89.7, new[] { Layer.Roads }, 14336d);
            Check(request.ForceInWater, "forcing roads the game calls in water is on unless turned off");
            request.ForceInWater = false;
            Check(!request.ForceInWater, "it can be turned off");
            return 2;
        }

        private static async Task<int> TheRoadsPlanCarriesTheOption()
        {
            (RoadsPlan plan, LayerReport _, RoadSubmission _, RoadSubmission _, RoadSubmission _) = await RoadRetryTests.Planned();
            Check(plan.ForceInWater, "the roads plan carries the request's option (on by default)");
            Check(!new RoadsPlan(Array.Empty<RoadSubmission>()).ForceInWater, "a plan built elsewhere (paths, tracks) does not force water unless told to");
            return 2;
        }

        private static int OnlyARefusalForWaterAloneGetsTheWaterPass()
        {
            Check(RoadsRetry.ForWaterPass("the game refused it: in water"), "a part refused for water alone is tried once more with the error off");
            Check(!RoadsRetry.ForWaterPass("the game refused it: in water, exceeds city limits"), "not when another error refuses it too (beyond the map tiles)");
            Check(!RoadsRetry.ForWaterPass("the game refused it: exceeds city limits"), "not for another error");
            Check(!RoadsRetry.ForWaterPass("the game refused it: in water (on a road or junction next to it)"), "not when the water is on a road next to it");
            Check(!RoadsRetry.ForWaterPass("a 3.0 m stretch is shorter than the 16.3 m the game can build, so it was not forced"), "not for a part held back as too short");
            Check(!RoadsRetry.ForWaterPass(null), "not for no reason");
            return 6;
        }

        private static async Task<int> AForcedWaterPartReportsTheRoadForced()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission a, RoadSubmission _, RoadSubmission _) = await RoadRetryTests.Planned();
            ImportReport applied = new ImportReport(new[] { planned })
                .WithRoadsRefused(plan, Array.Empty<RoadRefusal>(), new[] { new RoadForcing(a.RetryParts[2], RoadsReport.ForcedWaterReason) });
            LayerReport roads = applied.Layers.Single(l => l.Layer == Layer.Roads);
            ReportEntry entry = roads.Entries.Single(e => e.Feature == a.Feature);
            Check(entry.Outcome == Outcome.Forced, "a road with a part built in the water pass is Forced, not " + entry.Outcome);
            Check(entry.Reason.Contains("built although the game found water over part of it") && entry.Reason.Contains("1 of its 2 pieces"), "with the reason: " + entry.Reason);
            Check(!roads.Notes.Any(n => n.Contains("road ends")), "no road end is left open: " + string.Join(" | ", roads.Notes));
            return 3;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Force in water check failed: " + what);
        }
    }
}
