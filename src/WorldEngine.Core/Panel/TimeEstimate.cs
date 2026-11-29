using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>
    /// The work an Import has to do, counted as the time estimate (ticket #93) counts it: road, path
    /// and track pieces handed to the game, and trees. Known from the real plan once planning has
    /// finished (<see cref="FromPlan"/>); before the start guessed from the place check (<see cref="FromCheck"/>).
    /// </summary>
    public sealed class WorkUnits
    {
        /// <summary>
        /// Road pieces an Import plans per kilometre of road the place check measured: San Francisco
        /// at Everything 2261 km gave 31243 pieces (13.8), Yosemite 55.9 km gave 840 (15.0). Long rural
        /// roads are split into pieces of at most 200 m, so length predicts better than a count.
        /// </summary>
        public const double RoadPiecesPerKilometre = 14.5;

        /// <summary>Path pieces per road piece before the plan: San Francisco 0.60 at 100% and 120% (Yosemite's trails give 8; the plan replaces the guess).</summary>
        public const double PathPiecesPerRoadPiece = 0.6;

        /// <summary>Track pieces per road piece before the plan: San Francisco 0.027 (830 of 31243) and 0.030 (682 of 22726).</summary>
        public const double TrackPiecesPerRoadPiece = 0.027;

        /// <summary>Trees per square kilometre of the real-world area before the plan: San Francisco 300, Monaco 1700, Yosemite 2050.</summary>
        public const double TreesPerSquareKilometre = 1000;

        public WorkUnits(double roadPieces, double pathPieces, double trackPieces, double trees)
        {
            RoadPieces = Math.Max(0d, roadPieces); PathPieces = Math.Max(0d, pathPieces);
            TrackPieces = Math.Max(0d, trackPieces); Trees = Math.Max(0d, trees);
        }

        public double RoadPieces { get; }
        public double PathPieces { get; }
        public double TrackPieces { get; }
        public double Trees { get; }

        /// <summary>The work of a plan: its road, path and track submissions and its trees.</summary>
        public static WorkUnits FromPlan(ImportPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            return new WorkUnits(plan.Roads?.Submissions.Count ?? 0, plan.Paths?.Network.Submissions.Count ?? 0,
                plan.Rail?.Tracks.Submissions.Count ?? 0, plan.Trees?.Count ?? 0);
        }

        /// <summary>
        /// The work guessed from a place check (the roads of the 1:1 area at the Detail level it was
        /// made for) at a Scale: the roads of the smaller area the Scale shows, the other Layers by
        /// ratio to them or to the area. Null when the check measured no road.
        /// </summary>
        public static WorkUnits? FromCheck(PlaceCheck? check, int scalePercent, double mapSizeMetres)
        {
            if (check == null || check.RoadMetres <= 0d || scalePercent <= 0 || mapSizeMetres <= 0d) return null;
            double scale = scalePercent / 100d;
            double roads = check.RoadMetres / 1000d * ScaleAdvice.AreaShare(scale) * RoadPiecesPerKilometre;
            double realKilometres = mapSizeMetres / scale / 1000d;
            return new WorkUnits(roads, roads * PathPiecesPerRoadPiece, roads * TrackPiecesPerRoadPiece, realKilometres * realKilometres * TreesPerSquareKilometre);
        }
    }

    /// <summary>How long one step takes: a fixed part plus seconds per work unit.</summary>
    public sealed class StepRate
    {
        public StepRate(double fixedSeconds, double secondsPerUnit)
        {
            FixedSeconds = Math.Max(0d, fixedSeconds); SecondsPerUnit = Math.Max(0d, secondsPerUnit);
        }

        public double FixedSeconds { get; }
        public double SecondsPerUnit { get; }
    }

    /// <summary>
    /// The rate of every step of an Import on this machine (ticket #93): time per step = its work
    /// units x seconds per unit, plus a fixed part. Starts from <see cref="Defaults"/>, measured on our
    /// runs; after each finished Import the machine's measured rates are blended in (<see cref="Learn"/>)
    /// and kept in a small file in the mod's data folder (<see cref="ToText"/>, <see cref="Parse"/>).
    /// Nothing is sent anywhere.
    /// </summary>
    public sealed class ImportRates
    {
        public const string FileName = "time-rates.txt";
        public const string Format = "worldengine-time-rates/1";

        /// <summary>A finished Import's measured rate counts this much, the rates before it the rest.</summary>
        public const double RecentWeight = 0.6;

        /// <summary>A measured rate is first kept within this factor of the rate before it, so one odd run cannot swing the estimate.</summary>
        public const double MaximumSwing = 3d;

        /// <summary>
        /// Defaults from three finished Imports on the development machine at Everything, every Layer
        /// (game 1.6.4f1, 2026-11-27/28; step times from the Import log and the report's timing table):
        /// San Francisco 1:1 (37.7749, -122.4194): 31243 road, 18720 path and 830 track pieces, 61406
        /// trees; planning 244 s, roads 896 s, paths 403 s, rail 59 s, traffic control 137 s, upgrades
        /// 64 s, names 9.9 s, natural resources 11.5 s, water check 14 s, road check 150 s; 1998 s in all.
        /// San Francisco 120% (37.787936, -122.40752): 22726 road, 13477 path, 682 track pieces, 47292
        /// trees; planning 114 s, roads 506 s, paths 166 s, rail 38 s, traffic control 100 s, upgrades
        /// 25 s, names 6.5 s, water check 8.3 s, road check 84 s; 1058 s in all.
        /// Yosemite 1:1 (37.743769, -119.532378): 840 road, 6812 path, 0 track pieces, 422056 trees;
        /// planning 31 s (73 s with fresh downloads), roads 16.7 s, paths 19.9 s, trees 11.6 s, names
        /// 2.2 s, natural resources 4.1 s, water check 5.8 s; 96 s in all (136 s with fresh downloads).
        /// Road names, natural resources and the water check run a fixed number of frames, so they
        /// grow with the map's frame time, here counted per road piece. Paths cost per path piece and
        /// per road piece they may join (<see cref="Units"/>): one rate per path piece alone was 2.9 ms
        /// in Yosemite and 12 to 21 ms in San Francisco.
        /// </summary>
        public static readonly ImportRates Defaults = new ImportRates(new Dictionary<ImportStep, StepRate>
        {
            [ImportStep.Planning] = new StepRate(25, 0.0055),
            [ImportStep.Terrain] = new StepRate(0.1, 0),
            [ImportStep.Water] = new StepRate(0.1, 0),
            [ImportStep.Ground] = new StepRate(0.3, 0),
            [ImportStep.Roads] = new StepRate(1, 0.025),
            [ImportStep.Roundabouts] = new StepRate(0.1, 0.00003),
            [ImportStep.CulDeSacs] = new StepRate(0.2, 0.0001),
            [ImportStep.Rail] = new StepRate(0, 0.06),
            [ImportStep.Paths] = new StepRate(0, 0.0022),
            [ImportStep.TrafficControl] = new StepRate(0.5, 0.0044),
            [ImportStep.OutsideConnections] = new StepRate(0.5, 0.00003),
            [ImportStep.RoadUpgrades] = new StepRate(0, 0.0015),
            [ImportStep.RoadNames] = new StepRate(2, 0.00025),
            [ImportStep.Trees] = new StepRate(0.1, 0.000025),
            [ImportStep.NaturalResources] = new StepRate(4, 0.0002),
            [ImportStep.Climate] = new StepRate(0.5, 0),
            [ImportStep.WaterCheck] = new StepRate(6, 0.00025),
            [ImportStep.RoadCheck] = new StepRate(0.5, 0.0042),
        });

        /// <summary>Road pieces a path piece may join, in a Paths step's work units.</summary>
        public const double RoadPiecesPerPathUnit = 3d;

        private readonly IReadOnlyDictionary<ImportStep, StepRate> _rates;

        private ImportRates(IReadOnlyDictionary<ImportStep, StepRate> rates) { _rates = rates; }

        public StepRate this[ImportStep step] => _rates.TryGetValue(step, out StepRate? rate) ? rate : Defaults._rates[step];

        /// <summary>
        /// A step's work units: road pieces for planning and every step that works on the roads (and
        /// for the steps that run a fixed number of frames), track pieces for rail, path pieces plus
        /// three per road piece for paths (none without paths), trees for trees; none for the steps
        /// that only have a fixed part.
        /// </summary>
        public static double Units(ImportStep step, WorkUnits work) => step switch
        {
            ImportStep.Terrain or ImportStep.Water or ImportStep.Ground or ImportStep.Climate => 0d,
            ImportStep.Rail => work.TrackPieces,
            ImportStep.Paths => work.PathPieces > 0d ? work.PathPieces + RoadPiecesPerPathUnit * work.RoadPieces : 0d,
            ImportStep.Trees => work.Trees,
            _ => work.RoadPieces,
        };

        /// <summary>The seconds a step takes for this work.</summary>
        public double Seconds(ImportStep step, WorkUnits work)
        {
            StepRate rate = this[step];
            return rate.FixedSeconds + rate.SecondsPerUnit * Units(step, work);
        }

        /// <summary>
        /// These rates with a finished Import's measured step times blended in: a step with work units
        /// learns its seconds per unit (when it had enough units to measure), a step with only a fixed
        /// part learns that. Each measurement is kept within <see cref="MaximumSwing"/> of the rate
        /// before it, then counts <see cref="RecentWeight"/>.
        /// </summary>
        public ImportRates Learn(IReadOnlyDictionary<ImportStep, double> measuredSeconds, WorkUnits work)
        {
            if (measuredSeconds == null) throw new ArgumentNullException(nameof(measuredSeconds));
            if (work == null) throw new ArgumentNullException(nameof(work));
            var rates = ((ImportStep[])Enum.GetValues(typeof(ImportStep))).ToDictionary(s => s, s => this[s]);
            foreach (KeyValuePair<ImportStep, double> measured in measuredSeconds)
            {
                if (double.IsNaN(measured.Value) || double.IsInfinity(measured.Value) || measured.Value < 0d) continue;
                StepRate old = this[measured.Key];
                if (old.SecondsPerUnit > 0d)
                {
                    double units = Units(measured.Key, work);
                    if (units < MinimumUnits(measured.Key)) continue;
                    double perUnit = Blend(old.SecondsPerUnit, Math.Max(0d, measured.Value - old.FixedSeconds) / units);
                    rates[measured.Key] = new StepRate(old.FixedSeconds, perUnit);
                }
                else rates[measured.Key] = new StepRate(Blend(old.FixedSeconds, measured.Value), 0d);
            }
            return new ImportRates(rates);
        }

        /// <summary>Fewer units than this measure the fixed part more than the rate.</summary>
        private static double MinimumUnits(ImportStep step) => step switch
        {
            ImportStep.Rail => 50d,
            ImportStep.Paths => 1000d,
            ImportStep.Trees => 20000d,
            _ => 200d,
        };

        private static double Blend(double old, double measured)
        {
            if (old <= 0d) return measured;
            double kept = Math.Max(old / MaximumSwing, Math.Min(old * MaximumSwing, measured));
            return RecentWeight * kept + (1d - RecentWeight) * old;
        }

        /// <summary>The rates as the file keeps them: a format line, then per step its fixed seconds and its seconds per unit.</summary>
        public string ToText()
        {
            var text = new StringBuilder()
                .Append("# World Engine: how fast this machine ran each step of an Import, learnt after each finished Import.\n")
                .Append("# Step, fixed seconds, seconds per work unit. Delete this file to start again from the defaults.\n")
                .Append("format\t").Append(Format).Append('\n');
            foreach (ImportStep step in (ImportStep[])Enum.GetValues(typeof(ImportStep)))
                text.Append(step).Append('\t').Append(Number(this[step].FixedSeconds)).Append('\t').Append(Number(this[step].SecondsPerUnit)).Append('\n');
            return text.ToString();
        }

        /// <summary>
        /// The rates a file holds; the defaults for a missing or unreadable file or another format, and
        /// for each step it does not hold or holds no valid numbers for.
        /// </summary>
        public static ImportRates Parse(string? text)
        {
            if (string.IsNullOrEmpty(text)) return Defaults;
            var rates = new Dictionary<ImportStep, StepRate>();
            bool format = false;
            foreach (string raw in text!.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                string[] fields = line.Split('\t');
                if (fields[0] == "format")
                {
                    if (fields.Length != 2 || fields[1] != Format) return Defaults;
                    format = true;
                    continue;
                }
                if (fields.Length != 3 || !Enum.TryParse(fields[0], out ImportStep step) || !Enum.IsDefined(typeof(ImportStep), step)
                    || !TryNumber(fields[1], out double fixedSeconds) || !TryNumber(fields[2], out double perUnit)) continue;
                rates[step] = new StepRate(fixedSeconds, perUnit);
            }
            return format ? new ImportRates(rates) : Defaults;
        }

        private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        private static bool TryNumber(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value) && value >= 0d;
    }

    /// <summary>
    /// When each step of the running Import began and how long the finished ones took. The Mod tells
    /// it the current step every frame; a step that planned nothing and was passed over has no time.
    /// </summary>
    public sealed class StepTimes
    {
        private readonly Dictionary<ImportStep, double> _finished = new Dictionary<ImportStep, double>();
        private bool _started;

        /// <summary>The seconds each finished step took.</summary>
        public IReadOnlyDictionary<ImportStep, double> Finished => _finished;

        public ImportStep Current { get; private set; }

        /// <summary>When the current step began, from the Import's start.</summary>
        public TimeSpan CurrentStart { get; private set; }

        /// <summary>The Import is on <paramref name="step"/> at <paramref name="elapsed"/>; a change of step ends the one before.</summary>
        public void Observe(ImportStep step, TimeSpan elapsed)
        {
            if (_started && step == Current) return;
            if (_started) _finished[Current] = Math.Max(0d, (elapsed - CurrentStart).TotalSeconds);
            _started = true;
            Current = step;
            CurrentStart = elapsed;
        }

        /// <summary>The Import finished at <paramref name="elapsed"/>: the last step is done.</summary>
        public void Finish(TimeSpan elapsed)
        {
            if (!_started) return;
            _finished[Current] = Math.Max(0d, (elapsed - CurrentStart).TotalSeconds);
            _started = false;
        }
    }

    /// <summary>The time an Import takes before the start, and the time left while it runs (ticket #93).</summary>
    public static class TimeEstimate
    {
        /// <summary>
        /// Seconds of estimate the measured steps are weighed against: a correction needs this much
        /// finished work before it moves the estimate far, so the first short steps cannot swing it.
        /// </summary>
        public const double CorrectionPriorSeconds = 60d;

        /// <summary>
        /// The measured step times a finished Import may teach the rates (<see cref="ImportRates.Learn"/>):
        /// only steps the Import listed, not the step of a Layer that failed (it ended early or did
        /// nothing), and not a check of built roads that stopped early.
        /// </summary>
        public static IReadOnlyDictionary<ImportStep, double> Learnable(IReadOnlyDictionary<ImportStep, double> measured,
            IReadOnlyList<ImportStep> steps, IEnumerable<LayerProblem> problems, RoadCheckResult? roadCheck)
        {
            if (measured == null) throw new ArgumentNullException(nameof(measured));
            var listed = new HashSet<ImportStep>(steps);
            var failed = new HashSet<ImportStep>(problems.Select(p => ImportSteps.Of(p.Layer)));
            return measured.Where(m => listed.Contains(m.Key) && !failed.Contains(m.Key)
                    && !(m.Key == ImportStep.RoadCheck && (roadCheck == null || roadCheck.StoppedEarly)))
                .ToDictionary(m => m.Key, m => m.Value);
        }

        /// <summary>The seconds these steps take for this work.</summary>
        public static double Seconds(IEnumerable<ImportStep> steps, WorkUnits work, ImportRates rates) =>
            steps.Sum(step => rates.Seconds(step, work));

        /// <summary>
        /// How much slower (above 1) or faster than estimated this run is going: the finished steps'
        /// actual time against their estimate, after planning (planning waits for downloads).
        /// </summary>
        public static double Correction(StepTimes times, WorkUnits work, ImportRates rates)
        {
            double actual = 0d, estimated = 0d;
            foreach (KeyValuePair<ImportStep, double> step in times.Finished)
            {
                if (step.Key == ImportStep.Planning) continue;
                actual += step.Value;
                estimated += rates.Seconds(step.Key, work);
            }
            return Math.Max(0.25d, Math.Min(4d, (actual + CorrectionPriorSeconds) / (estimated + CorrectionPriorSeconds)));
        }

        /// <summary>
        /// Seconds left of the running Import: the rest of the current step (by the share it reports,
        /// else by the time it has run) plus the steps after it, corrected by how this run is going.
        /// Null while the plan is still being worked out.
        /// </summary>
        public static double? Left(IReadOnlyList<ImportStep> steps, ImportStep current, double share, TimeSpan elapsed,
            WorkUnits? work, ImportRates rates, StepTimes times)
        {
            if (work == null || current == ImportStep.Planning) return null;
            double factor = Correction(times, work, rates);
            double now = rates.Seconds(current, work) * factor;
            double inStep = times.Current == current ? Math.Max(0d, (elapsed - times.CurrentStart).TotalSeconds) : 0d;
            double rest = share > 0d && !double.IsNaN(share) ? now * (1d - Math.Min(1d, share)) : Math.Max(0d, now - inStep);
            return rest + steps.Where(s => s > current).Sum(s => rates.Seconds(s, work)) * factor;
        }
    }
}
