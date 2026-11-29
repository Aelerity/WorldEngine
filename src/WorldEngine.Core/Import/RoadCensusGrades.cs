using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    internal sealed partial class RoadCensusPlanner
    {
        private const double MaxCutDepth = 2.5;
        private const double MaxBankRise = 3;
        private const double ClearanceMargin = 0.15;

        // Keep the existing ends at their old heights. Only a new plain join carries the
        // vertical adjustment, so the game can preview and apply both stretches together.
        private void AddGrades(RoadCensusRequest request, RoadType type, RoadSubmission[] nearby, bool clearance,
            bool wet, Action<double, double?, string, string> add)
        {
            RoadSubmission s = request.Piece;
            double Ground(RoadPoint p) => _ground!(p.X, p.Z);
            double start = Height(s, 0, Ground(s.Start)), end = Height(s, 1, Ground(s.End));
            double Width(RoadSubmission p) => _nets(p).Width;
            var elevated = nearby.Select(p => Clearance.Elevated(p, _ground!)).ToArray();
            var overlaps = Clearance.Overlaps(nearby, Width, _ground!, focus: 0)
                .Select(o => (Pair: o, Before: Measure(o, (t, g) => Height(s, t, g), elevated[0]))).ToArray();
            var constraints = overlaps.Where(o => elevated[o.Before.Upper] && o.Before.Gap >= o.Before.Bottom
                    && o.Before.Gap < o.Before.Need)
                .OrderBy(o => request.Mark.HasValue ? Distance(request.Mark.Value, o.Before.At) : o.Before.Gap).ToArray();
            double StepAt(double t) => Math.Min(1, Math.Max(0, t));
            int steps = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / 2));
            var water = wet && _water != null
                ? Enumerable.Range(0, steps + 1).Select(i => i / (double)steps)
                    .Where(t => BridgeEmbankments.WetAcross(s, _water, type.WidthMeters, t)).ToArray()
                : Array.Empty<double>();

            if (clearance && constraints.Length != 0)
            {
                var conflict = constraints[0];
                bool raise = conflict.Before.Upper == 0 && s.Level > 0;
                bool cut = conflict.Before.Lower == 0 && s.Level == 0 && type.BuildsOnGround && _water != null;
                if (raise || cut)
                {
                    var points = conflict.Pair.Samples.Select(p => conflict.Pair.A == 0 ? p.Ta : p.Tb).ToArray();
                    foreach (double split in Splits((points.Min() + points.Max()) / 2))
                    {
                        double initial = start + (end - start) * split;
                        double target = initial;
                        foreach (var sample in conflict.Pair.Samples)
                        {
                            bool first = conflict.Pair.A == 0;
                            double t = first ? sample.Ta : sample.Tb;
                            int other = first ? conflict.Pair.B : conflict.Pair.A;
                            double otherHeight = Height(nearby[other], first ? sample.Tb : sample.Ta, first ? sample.GroundB : sample.GroundA);
                            double limit = otherHeight + (raise ? 1 : -1) * (conflict.Before.Need + ClearanceMargin);
                            double weight = Weight(t, split);
                            if (weight <= 1e-6) continue;
                            double required = initial + (limit - Profile(t, split, initial)) / weight;
                            target = raise ? Math.Max(target, required) : Math.Min(target, required);
                        }
                        if (Math.Abs(target - initial) < 0.05 || !Safe(split, target, cut, false)) continue;
                        if (Measure(conflict.Pair, (t, _) => Profile(t, split, target), Elevated(split, target)).Gap < conflict.Before.Need) continue;
                        add(split, target, raise ? "steeper grade" : "cutting", raise
                            ? FormattableString.Invariant($"uses a steeper grade within the prefab limit, raising the interior join {target - initial:0.00} m for clearance")
                            : FormattableString.Invariant($"uses a shallow cutting, lowering the interior join {Ground(RoadsFinish.PointAt(s, split)) - target:0.00} m for clearance"));
                    }
                }
            }

            // Only a shallow wet stretch between two dry ends fits an embankment here.
            if (s.Level == 0 && type.BuildsOnGround && water.Length != 0 && water[0] > 0 && water[water.Length - 1] < 1)
                foreach (double split in Splits((water[0] + water[water.Length - 1]) / 2))
                {
                    double initial = start + (end - start) * split;
                    double target = initial;
                    foreach (double t in water)
                        target = Math.Max(target, initial + (BankHeight(t) - Profile(t, split, initial)) / Weight(t, split));
                    if (!Safe(split, target, false, true)) continue;
                    add(split, target, "embankment", FormattableString.Invariant($"raises the wet interior onto a graded embankment, {target - Ground(RoadsFinish.PointAt(s, split)):0.00} m above ground at its join"));
                }

            IEnumerable<double> Splits(double centre) => new[] { Math.Min(0.8, Math.Max(0.2, centre)), 0.5 }.Distinct();

            double Profile(double t, double split, double height) => t <= split
                ? start + (height - start) * t / split : end + (height - end) * (1 - t) / (1 - split);

            static double Weight(double t, double split) => t <= split ? t / split : (1 - t) / (1 - split);

            bool Elevated(double split, double height) => elevated[0]
                || height - Ground(RoadsFinish.PointAt(s, split)) >= Clearance.ElevatedMetres;

            (int Upper, int Lower, double Gap, RoadPoint At, double Need, double Bottom) Measure(Clearance.Overlap o,
                Func<double, double, double> focus, bool focusElevated) =>
                Clearance.Measure(o, (i, t, g) => i == 0 ? focus(t, g) : Height(nearby[i], t, g), nearby, _types,
                    i => i == 0 ? focusElevated : elevated[i]);

            double BankHeight(double t)
            {
                double wing = type.WidthMeters / 2;
                RoadPoint p = RoadsFinish.PointAt(s, t);
                RoadPoint a = RoadsFinish.PointAt(s, StepAt(t - 0.01)), b = RoadsFinish.PointAt(s, StepAt(t + 0.01));
                double length = Distance(a, b);
                double dx = length > 0 ? (a.Z - b.Z) * wing / length : 0, dz = length > 0 ? (b.X - a.X) * wing / length : 0;
                double Surface(double x, double z) => _water!.IsSeaAt(x, z) ? 0d : _water.SeedSurfaceAt(x, z);
                double surface = new[] { Surface(p.X, p.Z), Surface(p.X + dx, p.Z + dz), Surface(p.X - dx, p.Z - dz) }
                    .Where(x => !double.IsNaN(x)).DefaultIfEmpty(double.PositiveInfinity).Max();
                return surface + ChannelGiveWay.FreeboardMetres;
            }

            bool Safe(double split, double target, bool cutting, bool bank)
            {
                if (double.IsInfinity(target) || double.IsNaN(target)) return false;
                double grade = Math.Min(type.MaxSlope ?? Bridges.GameSteepestGrade, DeckClearance.InterchangeRampGrade);
                RoadPoint join = RoadsFinish.PointAt(s, split);
                double offset = target - Ground(join);
                if (cutting && (offset >= -0.05 || offset < -MaxCutDepth) || bank && (offset <= 0 || offset > MaxBankRise)) return false;
                if (bank || cutting)
                    for (int i = 0; i <= steps; i++)
                    {
                        double t = i / (double)steps;
                        RoadPoint p = RoadsFinish.PointAt(s, t);
                        double h = Profile(t, split, target), g = Ground(p);
                        if (cutting)
                        {
                            double surface = _water!.HighestSurfaceAround(p.X, p.Z, type.WidthMeters / 2 + 2);
                            if (h < g - MaxCutDepth || h > g + 0.25 || h < 0
                                || h < surface + ChannelGiveWay.FreeboardMetres || BridgeEmbankments.WetAcross(s, _water, type.WidthMeters, t))
                                return false;
                        }
                        else if (h < g - 0.25 || h > g + MaxBankRise) return false;
                    }
                if (Math.Abs(target - start) > grade * RoadsFinish.Length(s, 0, split)
                    || Math.Abs(target - end) > grade * RoadsFinish.Length(s, split, 1)) return false;

                bool isElevated = Elevated(split, target);
                foreach (var o in overlaps)
                {
                    var after = Measure(o.Pair, (t, _) => Profile(t, split, target), isElevated);
                    if (o.Before.Upper != after.Upper && o.Before.Gap >= o.Before.Bottom) return false;
                    if ((after.Upper == 0 ? isElevated : elevated[after.Upper]) && after.Gap < after.Need
                        && (after.Gap >= after.Bottom || o.Before.Gap >= o.Before.Bottom)
                        && after.Gap < o.Before.Gap - 0.01) return false;
                }
                return true;
            }
        }

        private static double Height(RoadSubmission s, double t, double ground) => s.Level == 0 ? ground : s.HeightAt(t);
    }
}
