using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #93: the time an Import takes before the start and the time left while it runs, and
    /// the rates per step a machine keeps. The recorded runs are those in the comment on
    /// <see cref="ImportRates.Defaults"/>: their counts and their real durations.
    /// </summary>
    internal static class TimeEstimateTests
    {
        private static int _checks;

        // San Francisco 1:1 at Everything with every Layer, 2026-11-28: 1997.5 s in all.
        private static readonly WorkUnits SanFrancisco = new WorkUnits(31243, 18720, 830, 61406);
        private const double SanFranciscoSeconds = 1997.5;
        // San Francisco 120% (another centre): 1058.3 s.
        private static readonly WorkUnits SanFrancisco120 = new WorkUnits(22726, 13477, 682, 47292);
        private const double SanFrancisco120Seconds = 1058.3;
        // Yosemite 1:1, downloads from the cache: 95.7 s.
        private static readonly WorkUnits Yosemite = new WorkUnits(840, 6812, 0, 422056);
        private const double YosemiteSeconds = 95.7;
        // The place check of the San Francisco recording at Everything measured 2261.4 km of road in the 1:1 area.
        private const double SanFranciscoCheckedMetres = 2261400;

        private static readonly IReadOnlyList<ImportStep> Every = ImportSteps.For(PanelDefaults.Layers, recheckBuiltRoads: true);

        public static int Run()
        {
            _checks = 0;
            TheCheckOfBuiltRoadsOnlyWhenSwitchedOn();
            OnlyStepsThatRanAreLearnt();
            EstimateFromThePlan();
            EstimateFromThePlaceCheck();
            SubmissionShares(); WorkingOutThePlan();
            TimeLeftDuringTheRun();
            CorrectedAsStepsFinish();
            StepTimesAreMeasured();
            StoredRatesRoundTrip();
            RatesAreBlended();
            Wording();
            Console.WriteLine("Time estimate tests: PASS (" + _checks + ")");
            return _checks;
        }

        private static bool Within(double estimate, double actual, double low, double high) => estimate >= actual * low && estimate <= actual * high;

        /// <summary>The Developer switch "Check the built roads" off: the step is not listed, estimated or shown (standards review, bug 2).</summary>
        private static void TheCheckOfBuiltRoadsOnlyWhenSwitchedOn()
        {
            Check(!ImportSteps.For(PanelDefaults.Layers, recheckBuiltRoads: false).Contains(ImportStep.RoadCheck), "road check: no step with the switch off");
            Check(ImportSteps.For(PanelDefaults.Layers, recheckBuiltRoads: true).Contains(ImportStep.RoadCheck), "road check: a step with the switch on");
            double on = TimeEstimate.Seconds(ImportSteps.For(PanelDefaults.Layers, true), SanFrancisco, ImportRates.Defaults);
            double off = TimeEstimate.Seconds(ImportSteps.For(PanelDefaults.Layers, false), SanFrancisco, ImportRates.Defaults);
            // RoadCheck: 0.5 s + 4.2 ms x 31243 road pieces = 131.7 s.
            Check(Math.Abs(on - off - 131.7206) < 0.01, "road check: the estimate leaves out its 131.7 s with the switch off: " + (on - off));
            var model = new PanelModel();
            PanelView view = model.View(new PanelInput { Busy = true, RecheckBuiltRoads = false, Step = ImportStep.Roads });
            Check(view.Steps.All(s => s.Id != "RoadCheck"), "road check: not shown among the steps with the switch off");
        }

        /// <summary>
        /// Only steps that ran in full teach this machine's rates (standards review, bug 2): not a step
        /// the Import does not list, not the step of a Layer that failed, not a check of built roads
        /// that stopped early.
        /// </summary>
        private static void OnlyStepsThatRanAreLearnt()
        {
            var measured = new Dictionary<ImportStep, double>
            {
                [ImportStep.Planning] = 100, [ImportStep.Roads] = 800, [ImportStep.Trees] = 0.2, [ImportStep.RoadCheck] = 0.1,
            };
            IReadOnlyList<ImportStep> steps = ImportSteps.For(new[] { Layer.Roads, Layer.Trees }, recheckBuiltRoads: false);
            var failedTrees = new[] { new LayerProblem(Layer.Trees, "download failed", whilePlanning: false) };
            IReadOnlyDictionary<ImportStep, double> kept = TimeEstimate.Learnable(measured, steps, failedTrees, null);
            Check(kept.Keys.OrderBy(k => k).SequenceEqual(new[] { ImportStep.Planning, ImportStep.Roads }),
                "learn: the failed Layer's step and the unlisted road check are left out: " + string.Join(", ", kept.Keys));
            IReadOnlyList<ImportStep> withCheck = ImportSteps.For(new[] { Layer.Roads }, recheckBuiltRoads: true);
            Check(!TimeEstimate.Learnable(measured, withCheck, new LayerProblem[0], new RoadCheckResult(10, 31243, 0)).ContainsKey(ImportStep.RoadCheck),
                "learn: a check of built roads that stopped early is left out");
            Check(TimeEstimate.Learnable(measured, withCheck, new LayerProblem[0], new RoadCheckResult(31243, 31243, 5))[ImportStep.RoadCheck] == 0.1,
                "learn: a full check of built roads is kept");
        }

        /// <summary>The default rates put each recorded run near its real duration.</summary>
        private static void EstimateFromThePlan()
        {
            double sf = TimeEstimate.Seconds(Every, SanFrancisco, ImportRates.Defaults);
            Check(Within(sf, SanFranciscoSeconds, 0.75, 1.25), "plan: San Francisco 1:1 estimated " + sf.ToString("0") + " s against 1997.5 s");
            double sf120 = TimeEstimate.Seconds(Every, SanFrancisco120, ImportRates.Defaults);
            Check(Within(sf120, SanFrancisco120Seconds, 0.75, 1.25), "plan: San Francisco 120% estimated " + sf120.ToString("0") + " s against 1058.3 s");
            double yosemite = TimeEstimate.Seconds(Every, Yosemite, ImportRates.Defaults);
            Check(Within(yosemite, YosemiteSeconds, 0.75, 1.4), "plan: Yosemite estimated " + yosemite.ToString("0") + " s against 95.7 s");
            Check(PanelTexts.About(sf) == "about 27 minutes", "plan: San Francisco reads " + PanelTexts.About(sf) + " (it took 33)");
            double roads = ImportRates.Defaults.Seconds(ImportStep.Roads, SanFrancisco);
            Check(Math.Abs(roads - 782.075) < 0.01, "plan: the Roads step is 1 s plus 25 ms per road piece: " + roads);
            Check(ImportRates.Defaults.Seconds(ImportStep.Rail, Yosemite) == 0d, "plan: no track pieces, no rail time");
            Check(ImportRates.Units(ImportStep.Paths, new WorkUnits(500, 0, 0, 0)) == 0d, "plan: no path pieces, no path time");
            Check(TimeEstimate.Seconds(ImportSteps.For(new[] { Layer.Terrain }, recheckBuiltRoads: true), SanFrancisco, ImportRates.Defaults) < 200d,
                "plan: only the steps of the Layers selected count");
        }

        /// <summary>Before the start, from the roads the place check measured, at the Scale chosen.</summary>
        private static void EstimateFromThePlaceCheck()
        {
            var check = new PlaceCheck("sf", null, string.Empty, SanFranciscoCheckedMetres);
            WorkUnits work = WorkUnits.FromCheck(check, 100, 14336)!;
            Check(Math.Abs(work.RoadPieces - 32790) < 1, "check: 14.5 road pieces per km of road (the plan had 31243): " + work.RoadPieces);
            double before = TimeEstimate.Seconds(Every, work, ImportRates.Defaults);
            Check(Within(before, SanFranciscoSeconds, 0.75, 1.25), "check: San Francisco before the start " + before.ToString("0") + " s against 1997.5 s");
            WorkUnits larger = WorkUnits.FromCheck(check, 120, 14336)!;
            Check(Math.Abs(larger.RoadPieces - work.RoadPieces / 1.44) < 1, "check: at 120% the map shows 69% of the area and of its roads");
            Check(TimeEstimate.Seconds(Every, larger, ImportRates.Defaults) < before * 0.75, "check: a larger Scale takes less time");
            Check(WorkUnits.FromCheck(new PlaceCheck("sf", null, "no roads"), 100, 14336) == null, "check: a check that measured no road gives no estimate");
            Check(WorkUnits.FromCheck(check, 100, 0) == null, "check: no map, no estimate");
            Check(Math.Abs(work.Trees - 205521) < 1, "check: trees by the real-world area, 1000 per square km");
        }

        /// <summary>The share a step that hands pieces to the game reports: work, not pieces, since a piece left over costs many of the first pass.</summary>
        private static void SubmissionShares()
        {
            // Hong Kong's ground roads (2026-11-30): 18324 pieces, 935 left over after a first pass of 37 s; the rest took about 420 s.
            double afterFirstPass = SubmissionShare.Of(new[] { SubmissionShare.Phase.AfterFirstPass(18324, 935, "ground unchanged retry 1", 0) }, 100);
            Check(Math.Abs(afterFirstPass - 18324d / (18324 + 93500)) < 1e-9, "share: the first pass done is a sixth of the work, not all of it: " + afterFirstPass.ToString("0.000"));
            double halfSecond = SubmissionShare.Of(new[] { SubmissionShare.Phase.AfterFirstPass(18324, 935, "ground second pass", 0.5) }, 100);
            Check(Math.Abs(halfSecond - (18324 + 93500 * 0.7) / (18324 + 93500)) < 1e-9, "share: half way through the second pass");
            Check(SubmissionShare.Of(new[] { SubmissionShare.Phase.Done(1000, 50) }, 100) == 1d, "share: a phase handed over in full is done");
            // In the first pass the left over pieces are those set aside so far, scaled to the phase.
            SubmissionShare.Phase first = SubmissionShare.Phase.InFirstPass(1000, 500, 20);
            Check(first.Leftovers == 40, "share: 20 set aside in the first half means 40 expected");
            Check(SubmissionShare.Phase.InFirstPass(1000, 0, 0).Leftovers == 50, "share: before any piece, a twentieth is expected left over");
            double waiting = SubmissionShare.Of(new[] { SubmissionShare.Phase.Done(1000, 0), SubmissionShare.Phase.Waiting(1000, 0.05) }, 100);
            Check(Math.Abs(waiting - 1000d / (1000 + 1000 + 5000)) < 1e-9, "share: a phase still waiting counts with its expected left over pieces");
            Check(SubmissionShare.LeftoverShare(new[] { SubmissionShare.Phase.Done(1000, 200) }) == 0.2
                && SubmissionShare.LeftoverShare(new SubmissionShare.Phase[0]) == SubmissionShare.ExpectedLeftovers, "share: waiting phases take the share left over so far");
            double[] order = { SubmissionShare.LeftoverProgressOf("ground unchanged retry 1", 1), SubmissionShare.LeftoverProgressOf("ground alternatives 2", 0),
                SubmissionShare.LeftoverProgressOf("ground recovery", 0.5), SubmissionShare.LeftoverProgressOf("bridges second pass", 0), SubmissionShare.LeftoverProgressOf("bridges second pass", 1),
                SubmissionShare.LeftoverProgressOf("bridges water pass", 1) };
            Check(order.Zip(order.Skip(1), (a, b) => a <= b).All(x => x) && order[5] == 1d, "share: the passes over the left over pieces follow one another up to done");
            Check(SubmissionShare.LeftoverCost("roads") == 100 && SubmissionShare.LeftoverCost("paths") == 25, "share: a left over road costs 100 pieces, a path or track 25");
        }
        /// <summary>No number while the plan is worked out, or without a plan.</summary>
        private static void WorkingOutThePlan()
        {
            // While planning, the work is the guess from the place check: a rough number, planning's rest and every step after it.
            var planning = new StepTimes(); planning.Observe(ImportStep.Planning, TimeSpan.Zero);
            double all = TimeEstimate.Seconds(Every, SanFrancisco, ImportRates.Defaults);
            double early = TimeEstimate.Left(Every, ImportStep.Planning, 0, TimeSpan.FromSeconds(30), SanFrancisco, ImportRates.Defaults, planning)!.Value;
            Check(Math.Abs(early - (all - 30)) < 0.5, "left: while planning, the whole estimate less the time so far: " + early.ToString("0"));
            double planningSeconds = ImportRates.Defaults.Seconds(ImportStep.Planning, SanFrancisco);
            double slowPlan = TimeEstimate.Left(Every, ImportStep.Planning, 0, TimeSpan.FromSeconds(900), SanFrancisco, ImportRates.Defaults, planning)!.Value;
            Check(Math.Abs(slowPlan - (90 + all - planningSeconds)) < 0.5, "left: slow planning leaves a tenth of its time so far and does not slow the map steps: " + slowPlan.ToString("0"));
            Check(TimeEstimate.Left(Every, ImportStep.Roads, 0, TimeSpan.FromSeconds(30), null, ImportRates.Defaults, new StepTimes()) == null,
                "left: no number without a plan");
            Check(PanelTexts.TimeLeftLine(null) == "Time left: working out the plan", "left: the line without a number");
        }

        private static StepTimes TimesUpTo(params (ImportStep Step, double At)[] starts)
        {
            var times = new StepTimes();
            foreach ((ImportStep step, double at) in starts) times.Observe(step, TimeSpan.FromSeconds(at));
            return times;
        }

        /// <summary>The rest of the current step plus the later steps, falling as the step runs.</summary>
        private static void TimeLeftDuringTheRun()
        {
            // Planning took 244 s, the first three Layer steps their estimate (0.5 s).
            StepTimes times = TimesUpTo((ImportStep.Planning, 0), (ImportStep.Terrain, 244), (ImportStep.Water, 244.1), (ImportStep.Ground, 244.2), (ImportStep.Roads, 244.5));
            double atStart = TimeEstimate.Left(Every, ImportStep.Roads, 0, TimeSpan.FromSeconds(244.5), SanFrancisco, ImportRates.Defaults, times)!.Value;
            double whole = TimeEstimate.Seconds(Every.Where(s => s >= ImportStep.Roads), SanFrancisco, ImportRates.Defaults);
            Check(Math.Abs(atStart - whole) < 0.5, "left: at the start of Roads, Roads and every step after it: " + atStart.ToString("0") + " of " + whole.ToString("0"));
            double later = TimeEstimate.Left(Every, ImportStep.Roads, 0, TimeSpan.FromSeconds(544.5), SanFrancisco, ImportRates.Defaults, times)!.Value;
            Check(Math.Abs(atStart - later - 300) < 0.5, "left: five minutes into Roads, five minutes less");
            double overrun = TimeEstimate.Left(Every, ImportStep.Roads, 0, TimeSpan.FromSeconds(2000), SanFrancisco, ImportRates.Defaults, times)!.Value;
            // Past its estimate with no share reported: a tenth of the time so far again, and the later steps slower by how far it overran.
            double roadsEstimate = ImportRates.Defaults.Seconds(ImportStep.Roads, SanFrancisco), inRoads = 2000 - 244.5, restOfRoads = inRoads / 10;
            double slower = (0.5 + inRoads + restOfRoads + 60) / (0.5 + roadsEstimate + 60);
            Check(Math.Abs(overrun - (restOfRoads + (whole - roadsEstimate) * slower)) < 0.5, "left: a step past its estimate is still going and slows the steps after it: " + overrun.ToString("0"));
            Check(overrun > whole - roadsEstimate, "left: a step past its estimate raises the time left");

            // A step that reports its share: its own pace once a quarter is done, blended with the estimate before.
            Check(TimeEstimate.RestOfStep(100, 400, 0.5) == 400, "rest: half done in 400 s leaves 400 s, whatever the estimate");
            Check(TimeEstimate.RestOfStep(100, 400, 0.25) == 1200, "rest: a quarter done in 400 s leaves 1200 s");
            Check(Math.Abs(TimeEstimate.RestOfStep(100, 100, 0.05) - (0.2 * 1900 + 0.8 * 95)) < 1e-9, "rest: at a twentieth done the pace counts a fifth, the estimate the rest");
            Check(TimeEstimate.RestOfStep(100, 2, 0.5) == 50, "rest: in the first seconds the estimate alone");
            Check(TimeEstimate.RestOfStep(100, 30, 0) == 70 && TimeEstimate.RestOfStep(100, 500, 0) == 50, "rest: without a share the estimate less the time so far, then a tenth of the time so far");
            double pacedRoads = TimeEstimate.Left(Every, ImportStep.Roads, 0.5, TimeSpan.FromSeconds(244.5 + 1600), SanFrancisco, ImportRates.Defaults, times)!.Value;
            double pacedSlower = (0.5 + 3200 + 60) / (0.5 + roadsEstimate + 60);
            Check(Math.Abs(pacedRoads - (1600 + (whole - roadsEstimate) * pacedSlower)) < 0.5, "left: Roads half done after 1600 s leaves 1600 s and slower steps after it: " + pacedRoads.ToString("0"));

            StepTimes trees = TimesUpTo((ImportStep.Trees, 1000));
            double half = TimeEstimate.Left(Every, ImportStep.Trees, 0.5, TimeSpan.FromSeconds(1000), Yosemite, ImportRates.Defaults, trees)!.Value;
            double treeSeconds = ImportRates.Defaults.Seconds(ImportStep.Trees, Yosemite);
            double after = TimeEstimate.Seconds(Every.Where(s => s > ImportStep.Trees), Yosemite, ImportRates.Defaults);
            Check(Math.Abs(half - (treeSeconds / 2 + after)) < 0.01, "left: a step that knows how far it is leaves its share");
            Check(TimeEstimate.Left(Every, ImportStep.RoadCheck, 0, TimeSpan.FromSeconds(500), Yosemite, ImportRates.Defaults, TimesUpTo((ImportStep.RoadCheck, 499)))!.Value < 60,
                "left: under a minute at the end");
        }

        /// <summary>Each finished step's actual time corrects the steps still to come.</summary>
        private static void CorrectedAsStepsFinish()
        {
            var noSteps = new StepTimes();
            Check(TimeEstimate.Correction(noSteps, SanFrancisco, ImportRates.Defaults) == 1d, "correction: none before a step finished");
            // Roads took twice their 782 s: (1564.15 + 60) / (782.075 + 60) = 1.93.
            StepTimes slow = TimesUpTo((ImportStep.Planning, 0), (ImportStep.Roads, 244), (ImportStep.Roundabouts, 244 + 1564.15));
            double factor = TimeEstimate.Correction(slow, SanFrancisco, ImportRates.Defaults);
            Check(Math.Abs(factor - 1.9287) < 0.001, "correction: a slow Roads step makes the rest slower: " + factor.ToString("0.0000"));
            StepTimes onTime = TimesUpTo((ImportStep.Planning, 0), (ImportStep.Roads, 244), (ImportStep.Roundabouts, 244 + 782.075));
            double slowLeft = TimeEstimate.Left(Every, ImportStep.Roundabouts, 0, TimeSpan.FromSeconds(244 + 1564.15), SanFrancisco, ImportRates.Defaults, slow)!.Value;
            double onTimeLeft = TimeEstimate.Left(Every, ImportStep.Roundabouts, 0, TimeSpan.FromSeconds(244 + 782.075), SanFrancisco, ImportRates.Defaults, onTime)!.Value;
            Check(Math.Abs(slowLeft / onTimeLeft - factor) < 0.001, "correction: the steps still to come take the factor: " + slowLeft.ToString("0") + " against " + onTimeLeft.ToString("0"));
            StepTimes slowPlanning = TimesUpTo((ImportStep.Planning, 0), (ImportStep.Terrain, 900));
            Check(TimeEstimate.Correction(slowPlanning, SanFrancisco, ImportRates.Defaults) == 1d, "correction: slow downloads while planning do not slow the map steps");
            StepTimes quickTerrain = TimesUpTo((ImportStep.Terrain, 0), (ImportStep.Water, 0.001));
            double small = TimeEstimate.Correction(quickTerrain, SanFrancisco, ImportRates.Defaults);
            Check(small > 0.99 && small <= 1d, "correction: a short step hardly moves it: " + small.ToString("0.000"));
        }

        private static void StepTimesAreMeasured()
        {
            StepTimes times = TimesUpTo((ImportStep.Planning, 0), (ImportStep.Planning, 100), (ImportStep.Terrain, 244), (ImportStep.Roads, 245));
            Check(times.Finished.Count == 2 && times.Finished[ImportStep.Planning] == 244 && times.Finished[ImportStep.Terrain] == 1,
                "times: a change of step ends the one before");
            Check(times.Current == ImportStep.Roads && times.CurrentStart == TimeSpan.FromSeconds(245), "times: the current step and when it began");
            times.Finish(TimeSpan.FromSeconds(1141));
            Check(times.Finished[ImportStep.Roads] == 896, "times: the last step ends with the Import");
        }

        private static void StoredRatesRoundTrip()
        {
            string text = ImportRates.Defaults.ToText();
            Check(text.Contains("format\tworldengine-time-rates/1\n") && text.Contains("\nRoads\t1\t0.025\n") && !text.Contains('\r'), "file: a format line and one line per step: Roads 1 s and 25 ms per piece");
            Check(ImportRates.Parse(text).ToText() == text, "file: the rates read back as written");
            ImportRates learnt = ImportRates.Defaults.Learn(new Dictionary<ImportStep, double> { [ImportStep.Roads] = 1563.15 }, SanFrancisco);
            Check(ImportRates.Parse(learnt.ToText())[ImportStep.Roads].SecondsPerUnit == learnt[ImportStep.Roads].SecondsPerUnit, "file: learnt rates read back exactly");
            Check(ImportRates.Parse(null).ToText() == text && ImportRates.Parse(string.Empty).ToText() == text, "file: no file, the defaults");
            Check(ImportRates.Parse("format\tworldengine-time-rates/2\nRoads\t1\t9\n")[ImportStep.Roads].SecondsPerUnit == 0.025, "file: another format, the defaults");
            Check(ImportRates.Parse("Roads\t1\t9\n")[ImportStep.Roads].SecondsPerUnit == 0.025, "file: no format line, the defaults");
            ImportRates partial = ImportRates.Parse("format\tworldengine-time-rates/1\r\nRoads\t2\t0.03\r\nPaths\tx\t1\nTrees\t1\t-1\nNoSuchStep\t1\t1\n");
            Check(partial[ImportStep.Roads].FixedSeconds == 2 && partial[ImportStep.Roads].SecondsPerUnit == 0.03, "file: a step's line is read (CRLF too)");
            Check(partial[ImportStep.Paths].SecondsPerUnit == 0.0022 && partial[ImportStep.Trees].SecondsPerUnit == 0.000025 && partial[ImportStep.Rail].SecondsPerUnit == 0.06,
                "file: a missing or unreadable step keeps its default");
        }

        private static void RatesAreBlended()
        {
            // Roads at 50 ms per piece on this machine: (1563.15 - 1) / 31243 = 0.05; 0.6 x 0.05 + 0.4 x 0.025 = 0.04.
            ImportRates once = ImportRates.Defaults.Learn(new Dictionary<ImportStep, double> { [ImportStep.Roads] = 1563.15 }, SanFrancisco);
            Check(Math.Abs(once[ImportStep.Roads].SecondsPerUnit - 0.04) < 1e-9 && once[ImportStep.Roads].FixedSeconds == 1,
                "blend: weighted to the recent run: " + once[ImportStep.Roads].SecondsPerUnit);
            Check(once[ImportStep.Paths].SecondsPerUnit == 0.0022, "blend: a step not measured keeps its rate");
            ImportRates twice = once.Learn(new Dictionary<ImportStep, double> { [ImportStep.Roads] = 1563.15 }, SanFrancisco);
            Check(Math.Abs(twice[ImportStep.Roads].SecondsPerUnit - 0.046) < 1e-9, "blend: a second such run comes closer: " + twice[ImportStep.Roads].SecondsPerUnit);
            ImportRates odd = ImportRates.Defaults.Learn(new Dictionary<ImportStep, double> { [ImportStep.Roads] = 100000 }, SanFrancisco);
            Check(Math.Abs(odd[ImportStep.Roads].SecondsPerUnit - 0.055) < 1e-9, "blend: one odd run counts as at most three times the rate: " + odd[ImportStep.Roads].SecondsPerUnit);
            ImportRates few = ImportRates.Defaults.Learn(new Dictionary<ImportStep, double> { [ImportStep.Roads] = 100, [ImportStep.Trees] = 30 }, new WorkUnits(100, 0, 0, 1000));
            Check(few[ImportStep.Roads].SecondsPerUnit == 0.025 && few[ImportStep.Trees].SecondsPerUnit == 0.000025, "blend: too few pieces to measure a rate");
            ImportRates climate = ImportRates.Defaults.Learn(new Dictionary<ImportStep, double> { [ImportStep.Climate] = 2 }, Yosemite);
            Check(Math.Abs(climate.For(ImportRates.MapSize.Small, ImportStep.Climate).FixedSeconds - 1.1) < 1e-9, "blend: a fixed step learns its fixed part, within three times: " + climate.For(ImportRates.MapSize.Small, ImportStep.Climate).FixedSeconds);
            Check(climate[ImportStep.Climate].FixedSeconds == 0.5, "sizes: a small map's Import does not teach the city rates");
            // Yosemite's measured steps on the defaults: the paths took 19.9 s for 9332 units.
            ImportRates yosemite = ImportRates.Defaults.Learn(new Dictionary<ImportStep, double> { [ImportStep.Paths] = 19.9, [ImportStep.Roads] = 16.7 }, Yosemite);
            Check(Math.Abs(yosemite.For(ImportRates.MapSize.Small, ImportStep.Paths).SecondsPerUnit - (0.6 * (19.9 - 10) / 9332 + 0.4 * 0.0012)) < 1e-9, "blend: the Yosemite paths, after the small maps' 10 s fixed part");
            Check(TimeEstimate.Seconds(Every, Yosemite, yosemite) < TimeEstimate.Seconds(Every, Yosemite, ImportRates.Defaults), "blend: a faster run lowers the next estimate");
            // Sizes (2026-11-30): two Queenstown runs had lowered San Francisco's estimate from 23 to 15 minutes.
            Check(TimeEstimate.Seconds(Every, SanFrancisco, yosemite) == TimeEstimate.Seconds(Every, SanFrancisco, ImportRates.Defaults), "sizes: a small map's run leaves a city's estimate alone");
            ImportRates city = ImportRates.Defaults.Learn(new Dictionary<ImportStep, double> { [ImportStep.Roads] = 1563.15 }, SanFrancisco);
            Check(TimeEstimate.Seconds(Every, Yosemite, city) == TimeEstimate.Seconds(Every, Yosemite, ImportRates.Defaults), "sizes: a city's run leaves a small map's estimate alone");
            var queenstown = new WorkUnits(6855, 6943, 0, 1075739);
            double q = TimeEstimate.Seconds(Every, queenstown, ImportRates.Defaults);
            Check(q > 200 && q < 280, "sizes: Queenstown estimated " + q.ToString("0") + " s against 242 s");
            var paris = new WorkUnits(45800, 43000, 5460, 300000);
            double large = TimeEstimate.Seconds(Every, paris, ImportRates.Defaults);
            Check(large > 3400 && large < 4800, "sizes: Paris estimated " + large.ToString("0") + " s against 4192 s");
            Check(ImportRates.SizeOf(queenstown) == ImportRates.MapSize.Small && ImportRates.SizeOf(SanFrancisco) == ImportRates.MapSize.City && ImportRates.SizeOf(paris) == ImportRates.MapSize.Large, "sizes: each run teaches its own size");
            var between = new WorkUnits(40000, 0, 0, 0);
            double roadsBetween = ImportRates.Defaults.Seconds(ImportStep.Roads, between);
            Check(Math.Abs(roadsBetween - (0.5 * (1 + 0.025 * 40000) + 0.5 * (1 + 0.0277 * 40000))) < 1e-6, "sizes: between two sizes, between their rates: " + roadsBetween);
            ImportRates stored = ImportRates.Parse(yosemite.ToText());
            Check(stored.ToText() == yosemite.ToText() && stored.ToText().Contains("\nSmall:Paths\t10\t")
                && stored.For(ImportRates.MapSize.Small, ImportStep.Paths).SecondsPerUnit == yosemite.For(ImportRates.MapSize.Small, ImportStep.Paths).SecondsPerUnit, "sizes: a size's learnt rates are kept in the file");
        }

        private static void Wording()
        {
            Check(PanelTexts.About(0) == "less than a minute" && PanelTexts.About(59) == "less than a minute", "words: under a minute");
            Check(PanelTexts.About(60) == "about 1 minute" && PanelTexts.About(89) == "about 1 minute", "words: one minute");
            Check(PanelTexts.About(90) == "about 2 minutes" && PanelTexts.About(1500) == "about 25 minutes", "words: rounded to whole minutes");
            Check(PanelTexts.EstimateLine(1500) == "Estimated time: about 25 minutes", "words: the estimate before the start");
            Check(PanelTexts.TimeLeftLine(840) == "About 14 minutes left" && PanelTexts.TimeLeftLine(30) == "Less than a minute left", "words: the time left");
            Check(PanelTexts.MiniBarLine(5, 18, ImportStep.Roads, 840) == "Building roads, step 5 of 18, about 14 minutes left"
                && PanelTexts.MiniBarLine(1, 18, ImportStep.Planning, null) == "Working out the plan, step 1 of 18", "words: the small bar carries the time left once there is a number");
            Check(new[] { PanelTexts.About(5000), PanelTexts.EstimateLine(10), PanelTexts.TimeLeftLine(null), PanelTexts.TimeLeftLine(7000) }.All(t => t.All(c => c < 128)), "words: ASCII");
        }

        private static void Check(bool ok, string name)
        {
            _checks++;
            if (!ok) throw new InvalidOperationException("FAIL  " + name);
            Console.WriteLine("PASS  " + name);
        }
    }
}
