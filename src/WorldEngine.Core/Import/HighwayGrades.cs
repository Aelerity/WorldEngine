using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    internal static class HighwayGrades
    {
        internal const double ReversalGrade = 0.04;
        internal const double HumpMetres = 1;

        internal static void Smooth(RoadsPlan plan, RoadCatalogue catalogue, TerrainPlan terrain, TerrainPlan original,
            WaterPlan? water, Func<RoadSubmission, bool> highway, List<ReportEntry> report, Action? shoreClearance = null,
            Func<RoadSubmission, bool>? ramp = null, Func<RoadSubmission, bool>? arterial = null, bool protectSpill = false)
        {
            IReadOnlyList<RoadSubmission> pieces = plan.Submissions;
            if (!pieces.Any(highway)) { shoreClearance?.Invoke(); return; }
            var types = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First());
            var joins = new Dictionary<string, List<(int Index, bool Start)>>(StringComparer.Ordinal);
            for (int i = 0; i < pieces.Count; i++)
            {
                Add(pieces[i].StartEndpoint, (i, true));
                Add(pieces[i].EndEndpoint, (i, false));
            }

            double Ground(RoadPoint p) => terrain.HeightAt(p.X, p.Z);
            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out var type) ? type.WidthMeters : 8d;
            double Grade(RoadSubmission s) => Math.Min(Bridges.GameSteepestGrade,
                types.TryGetValue(s.PrefabId, out var type) ? type.MaxSlope ?? Bridges.GameSteepestGrade : Bridges.GameSteepestGrade);
            double Height(int i, double t) => pieces[i].Level == 0 ? Ground(RoadsFinish.PointAt(pieces[i], t)) : pieces[i].HeightAt(t);
            double Away((int Index, bool Start) arm) => GradeAway(arm, Height);
            double GradeAway((int Index, bool Start) arm, Func<int, double, double> height)
            {
                double end = arm.Start ? 0d : 1d, near = arm.Start ? 0.25 : 0.75;
                RoadSubmission s = pieces[arm.Index];
                double distance = Distance(RoadsFinish.PointAt(s, end), RoadsFinish.PointAt(s, near));
                return distance > 0.5 ? (height(arm.Index, near) - height(arm.Index, end)) / distance : 0;
            }

            // Ground roads use the terrain itself. Protect the terrain under decks and portals,
            // water, and the terrain heights at junctions with other roads.
            var protectedCells = new HashSet<(int, int)>();
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission s = pieces[i];
                if (s.Level == 0) continue;
                int steps = Math.Max(1, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / terrain.GridSpacingMetres));
                for (int k = 0; k <= steps; k++)
                    foreach (var cell in Cells(RoadsFinish.PointAt(s, k / (double)steps), Width(s) / 2 + terrain.GridSpacingMetres))
                        protectedCells.Add(cell.Key);
            }

            foreach (var join in joins.Values.Where(j => j.Count > 2))
                foreach (var arm in join)
                    ProtectPoint(arm.Start ? pieces[arm.Index].Start : pieces[arm.Index].End, protectedCells);

            var groundChanged = new HashSet<int>();
            int remainingFill = 0;
            bool[]? wetBlocks = null;
            var waterFloors = new Dictionary<(int, int), double>();
            var cuts = new Dictionary<(int Row, int Column), double>();
            WaterSpreadResult? rampForecast = null;
            var highwayBounds = new Lazy<((double MinX, double MaxX, double MinZ, double MaxZ) Bounds, RoadSubmission Road)[]>(() =>
                pieces.Where(s => s.Level == 0 && highway(s)).Select(s => (RoadsFinish.Bounds(s, terrain.GridSpacingMetres), s)).ToArray());
            bool graded = false;
            if (shoreClearance != null && water?.HasInlandWater == true && pieces.Any(s => s.Level == 0 && highway(s)))
            {
                TerrainPlan ungraded = terrain.CopyHeights();
                ReportEntry[] before = report.ToArray();
                GradeGroundProfiles();
                bool needsFill = false;
                if (cuts.Count > 0)
                {
                    WaterSpreadResult forecast = WaterSpread.Forecast(water, terrain.HeightAt, pieces, Width);
                    RestoreWetCuts(forecast, gradingWithApproachFill: true);
                    (needsFill, graded) = ProtectFromWater(forecast);
                }
                if (!graded)
                {
                    terrain.RestoreHeights(ungraded);
                    report.Clear();
                    report.AddRange(before);
                    groundChanged.Clear();
                    // If grading spent the fill needed to keep a highway dry, protect its water
                    // approaches first instead. Otherwise leave ordinary shoreline work first.
                    if (needsFill) ProtectFromWater(WaterSpread.Forecast(water, terrain.HeightAt, pieces, Width));
                }
            }
            // Spill repairs share the terrain allowance with quays. Protect the approaches first,
            // then forecast again because closing one bank can expose another spill entrance.
            if (protectSpill && water?.HasInlandWater == true)
                for (int pass = 0; pass < 2; pass++)
                    ProtectFromWater(WaterSpread.Forecast(water, terrain.HeightAt, pieces, Width));
            shoreClearance?.Invoke();

            var touched = new HashSet<int>();
            var overlapByPiece = new Lazy<ILookup<int, Clearance.Overlap>>(() =>
                Clearance.Overlaps(pieces, Width, terrain.HeightAt)
                    .SelectMany(o => new[] { (Index: o.A, Overlap: o), (Index: o.B, Overlap: o) })
                    .ToLookup(o => o.Index, o => o.Overlap));

            // Keep shared junctions and portals fixed. Inside a mapped tunnel, a split of
            // the same way can be regraded with the same clearance checks as a deck.
            foreach (var join in joins.Values)
            {
                if (join.Count != 2) continue;
                var a = join[0]; var b = join[1];
                RoadSubmission first = pieces[a.Index], second = pieces[b.Index];
                bool tunnel = first.Level < 0;
                if (first == second || !highway(first) || !highway(second) || first.Level == 0 || first.Level != second.Level
                    || tunnel && first.SourceId != second.SourceId
                    || !Reverses(Away(a), Away(b)) || !Continues(first, a.Start, second, b.Start)) continue;
                int sign = tunnel ? -1 : 1;
                double farA = Height(a.Index, a.Start ? 1 : 0), farB = Height(b.Index, b.Start ? 1 : 0);
                double lengthA = RoadsFinish.LengthOf(first), lengthB = RoadsFinish.LengthOf(second);
                double target = farA + (farB - farA) * lengthA / (lengthA + lengthB);
                if (Math.Abs(target - farA) > Grade(first) * lengthA || Math.Abs(target - farB) > Grade(second) * lengthB
                    || first.Crossings.Count != 0 && sign * target < sign * Height(a.Index, a.Start ? 0 : 1)
                    || second.Crossings.Count != 0 && sign * target < sign * Height(b.Index, b.Start ? 0 : 1)
                    || sign * target < sign * Ground(a.Start ? first.Start : first.End)) continue;

                double Proposed(int index, double t, double ground)
                {
                    if (index == a.Index) return farA + (target - farA) * (a.Start ? 1 - t : t);
                    if (index == b.Index) return farB + (target - farB) * (b.Start ? 1 - t : t);
                    return pieces[index].Level == 0 ? ground : pieces[index].HeightAt(t);
                }

                if (!SafeProfile(a.Index) || !SafeProfile(b.Index)) continue;
                SetEnd(a); SetEnd(b);

                bool SafeProfile(int index)
                {
                    RoadSubmission s = pieces[index];
                    for (int k = 0; k <= 16; k++)
                    {
                        double t = k / 16d, ground = Ground(RoadsFinish.PointAt(s, t));
                        if (sign * Proposed(index, t, ground) < Math.Min(sign * ground, sign * s.HeightAt(t))) return false;
                    }
                    foreach (var overlap in overlapByPiece.Value[index])
                    {
                        var before = Clearance.Measure(overlap, (i, t, g) => pieces[i].Level == 0 ? g : pieces[i].HeightAt(t),
                            pieces, types, i => Clearance.Elevated(pieces[i], terrain.HeightAt));
                        var after = Clearance.Measure(overlap, Proposed, pieces, types, i => Clearance.Elevated(pieces[i], terrain.HeightAt));
                        if (before.Upper != after.Upper || after.Gap + 1e-6 < Math.Min(before.Gap, before.Need)) return false;
                    }
                    return true;
                }

                void SetEnd((int Index, bool Start) arm)
                {
                    RoadSubmission s = pieces[arm.Index];
                    if (arm.Start) { s.StartHeightMetres = target; s.StartElevationMetres = target - Ground(s.Start); }
                    else { s.EndHeightMetres = target; s.EndElevationMetres = target - Ground(s.End); }
                    touched.Add(arm.Index);
                }
            }

            if (!graded)
            {
                GradeGroundProfiles();
                if (water != null && cuts.Count > 0)
                    RestoreWetCuts(WaterSpread.Forecast(water, terrain.HeightAt, pieces, Width), gradingWithApproachFill: false);
            }

            void GradeGroundProfiles()
            {
                remainingFill = RoadWaterClearance.RemainingFillSamples(terrain, original);
                wetBlocks = water?.WetBlocks(RoadQuays.CellsPerBlock);
                waterFloors.Clear();
                cuts.Clear();
                rampForecast = null;
                foreach (var join in joins.Values)
                {
                    if (join.Count != 2) continue;
                    var a = join[0]; var b = join[1];
                    RoadSubmission first = pieces[a.Index], second = pieces[b.Index];
                    bool divided = arterial != null && (Divided(first) || Divided(second));
                    bool carriageway = highway(first) && highway(second);
                    if (first == second || first.Level != 0 || second.Level != 0 || !divided && !carriageway
                        || !Continues(first, a.Start, second, b.Start) || !Reverses(Away(a), Away(b))) continue;
                    GradeGround(new[] { (a.Index, a.Start), (b.Index, !b.Start) }, a, b, keepFillFootprint: !carriageway);
                }
                for (int i = 0; i < pieces.Count; i++)
                {
                    bool carriageway = highway(pieces[i]);
                    if (pieces[i].Level != 0 || !carriageway && arterial?.Invoke(pieces[i]) != true) continue;
                    if (Hump(t => Height(i, t)) > HumpMetres) GradeGround(new[] { (i, false) }, null, null, keepFillFootprint: !carriageway);
                }
                if (ramp == null) return;
                foreach (var join in joins)
                {
                    var arms = join.Value;
                    if (arms.Count != 3 || arms.Any(a => pieces[a.Index].Level != 0 || !highway(pieces[a.Index]))) continue;
                    var ramps = arms.Where(a => ramp(pieces[a.Index])).ToArray();
                    if (ramps.Length != 1) continue;
                    var branch = ramps[0];
                    var through = arms.Where(a => a.Index != branch.Index && a.Start != branch.Start).ToArray();
                    if (through.Length != 1
                        || GroundRoadRecovery.Angle(pieces[branch.Index], pieces[through[0].Index], join.Key) < 165) continue;
                    double mismatch = Math.Abs(Away(branch) + Away(through[0]));
                    if (mismatch <= 0.01) continue;
                    GradeGround(new[] { (branch.Index, !branch.Start) }, branch, through[0], matchRamp: true);
                }
            }

            static bool Divided(RoadSubmission road) => road.StartEndpoint.StartsWith("divided:", StringComparison.Ordinal)
                || road.EndEndpoint.StartsWith("divided:", StringComparison.Ordinal);

            void RestoreWetCuts(WaterSpreadResult forecast, bool gradingWithApproachFill)
            {
                foreach (var cut in cuts)
                {
                    var (row, col) = cut.Key;
                    var (x, z) = terrain.PositionOf(row, col);
                    double surface = forecast.SurfaceAt(x, z);
                    // In a basin already below the predicted surface, a partial bank can redirect
                    // water without drying the road. Only try that as part of filling the approaches.
                    if (double.IsNaN(surface) || !gradingWithApproachFill && cut.Value < surface) continue;
                    terrain.RaiseTo(row, col, Math.Min(cut.Value, surface + ChannelGiveWay.FreeboardMetres));
                }
            }

            foreach (int i in touched)
            {
                RoadSubmission s = pieces[i];
                if (s.RetryParts.Count > 0)
                    RoadsFinish.AddRetryParts(s, "highway-grade:" + i.ToString(CultureInfo.InvariantCulture), s.RetryParts[0].MinimumLengthMetres, terrain.HeightAt);
            }
            if (touched.Count + groundChanged.Count == 0) return;
            var changedFeatures = new HashSet<string>(touched.Concat(groundChanged).Select(i => pieces[i].Feature), StringComparer.Ordinal);
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !changedFeatures.Contains(e.Feature)) continue;
                string note = "the height profile was graded along the carriageway or ramp";
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome,
                    e.Feature, e.Reason.Length == 0 ? note : e.Reason + "; " + note, e.Count);
            }

            (bool NeedsFill, bool HighwayProtected) ProtectFromWater(WaterSpreadResult forecast)
            {
                var roadBanks = RoadWaterClearance.RaiseSpillBanks(pieces, Width, water!, forecast, terrain, original, report);
                int left = RoadWaterClearance.RemainingFillSamples(terrain, original);
                double grid = terrain.GridSpacingMetres, unit = terrain.HeightScaleMetres / ushort.MaxValue;
                var approaches = new List<(int Index, Dictionary<(int, int), double> Patch, bool HoldsBank, bool WetHighway)>();
                for (int index = 0; index < pieces.Count; index++)
                {
                    RoadSubmission road = pieces[index];
                    if (!RoadWaterClearance.OnGround(road)) continue;
                    double reach = Math.Max(Width(road) / 2, water!.CellSizeMetres / Math.Sqrt(2));
                    var bounds = RoadsFinish.Bounds(road, reach);
                    var banks = roadBanks.Where(b => b.At.X >= bounds.MinX && b.At.X <= bounds.MaxX
                        && b.At.Z >= bounds.MinZ && b.At.Z <= bounds.MaxZ).ToArray();
                    bool carriesHighway = highway(road);
                    if (!carriesHighway && banks.Length == 0) continue;
                    double length = RoadsFinish.LengthOf(road);
                    int steps = Math.Max(1, (int)Math.Ceiling(length / (grid / 2)));
                    var points = new RoadPoint[steps + 1];
                    var floors = new double[steps + 1];
                    double fall = Math.Min(Grade(road), carriesHighway ? Bridges.MotorwayGrade : Bridges.StreetGrade) * length / steps;
                    bool holdsBank = false;
                    bool wetHighway = false;
                    for (int i = 0; i <= steps; i++)
                    {
                        RoadPoint p = points[i] = RoadsFinish.PointAt(road, i / (double)steps);
                        double surface = forecast.SurfaceAt(p.X, p.Z);
                        floors[i] = carriesHighway && surface - Ground(p) >= WaterSpread.WetMetres ? surface + ChannelGiveWay.FreeboardMetres : double.NegativeInfinity;
                        wetHighway |= !double.IsNegativeInfinity(floors[i]);
                        foreach (var bank in banks)
                            if (Distance(p, bank.At) <= reach)
                            {
                                floors[i] = Math.Max(floors[i], bank.Floor);
                                holdsBank = true;
                            }
                    }
                    if (floors.All(double.IsNegativeInfinity)) continue;
                    for (int i = 1; i <= steps; i++) floors[i] = Math.Max(floors[i], floors[i - 1] - fall);
                    for (int i = steps - 1; i >= 0; i--) floors[i] = Math.Max(floors[i], floors[i + 1] - fall);
                    var patch = new Dictionary<(int, int), double>();
                    for (int i = 0; i <= steps; i++)
                    {
                        if (floors[i] <= Ground(points[i])) continue;
                        foreach (var cell in Cells(points[i], Width(road) / 2 + grid))
                        {
                            var (row, col) = cell.Key;
                            double height = floors[i] + unit;
                            if (protectedCells.Contains(cell.Key) || water!.IsWaterAt(cell.At.X, cell.At.Z)
                                || height <= terrain.HeightMetres(row, col)
                                || height > original.HeightMetres(row, col) + BridgeEmbankments.MaxFillRise) continue;
                            if (!patch.TryGetValue(cell.Key, out double previous) || height > previous) patch[cell.Key] = height;
                        }
                    }
                    if (patch.Count != 0) approaches.Add((index, patch, holdsBank, wetHighway));
                }
                bool protectedHighway = false;
                foreach (var approach in approaches.OrderByDescending(a => a.HoldsBank))
                {
                    int fill = approach.Patch.Keys.Count(c => terrain.HeightMetres(c.Item1, c.Item2) <= original.HeightMetres(c.Item1, c.Item2));
                    if (fill > left) continue;
                    foreach (var cell in approach.Patch) terrain.RaiseTo(cell.Key.Item1, cell.Key.Item2, cell.Value);
                    left -= fill;
                    groundChanged.Add(approach.Index);
                    protectedHighway |= approach.WetHighway;
                }
                return (approaches.Any(a => a.WetHighway), protectedHighway);
            }

            void GradeGround((int Index, bool Reverse)[] run, (int Index, bool Start)? a, (int Index, bool Start)? b,
                bool matchRamp = false, bool keepFillFootprint = false)
            {
                double start = Height(run[0].Index, run[0].Reverse ? 1 : 0);
                double end = Height(run[run.Length - 1].Index, run[run.Length - 1].Reverse ? 0 : 1);
                double total = run.Sum(p => RoadsFinish.LengthOf(pieces[p.Index]));
                if (total <= 0 || Math.Abs(end - start) / total > run.Min(p => Grade(pieces[p.Index]))) return;

                var first = pieces[run[0].Index];
                var last = pieces[run[run.Length - 1].Index];
                var anchors = new HashSet<(int, int)>();
                ProtectPoint(run[0].Reverse ? first.End : first.Start, anchors);
                ProtectPoint(run[run.Length - 1].Reverse ? last.Start : last.End, anchors);
                var patch = new Dictionary<(int, int), double>();
                var distance = new Dictionary<(int, int), double>();
                double travelled = 0, heightUnit = terrain.HeightScaleMetres / ushort.MaxValue;
                double gradeAdjustment = matchRamp ? -Away(b!.Value) * total - (end - start) : 0;
                foreach (var part in run)
                {
                    RoadSubmission s = pieces[part.Index];
                    double length = RoadsFinish.LengthOf(s);
                    int steps = Math.Max(1, (int)Math.Ceiling(length / (terrain.GridSpacingMetres / 2)));
                    double flat = Width(s) / 2 + terrain.GridSpacingMetres;
                    for (int k = 0; k <= steps; k++)
                    {
                        double t = k / (double)steps, along = travelled + t * length;
                        RoadPoint p = RoadsFinish.PointAt(s, part.Reverse ? 1 - t : t);
                        double target = start + (end - start) * along / total;
                        if (matchRamp) target += gradeAdjustment * t * (1 - t) * (1 - t);
                        foreach (var cell in Cells(p, flat + ChannelGiveWay.MaxBankMetres))
                        {
                            if (protectedCells.Contains(cell.Key) || anchors.Contains(cell.Key) || (distance.TryGetValue(cell.Key, out double closest) && closest <= cell.Distance)
                                || water?.IsWaterAt(cell.At.X, cell.At.Z) == true) continue;
                            var (row, column) = cell.Key;
                            double ground = terrain.HeightMetres(row, column);
                            double taper = Math.Min(1, Math.Min(along, total - along) / terrain.GridSpacingMetres);
                            double change = (target - ground) * taper;
                            change = Math.Sign(change) * Math.Max(0, Math.Abs(change) - Math.Max(0, cell.Distance - flat) / ChannelGiveWay.BankPerMetre);
                            if (matchRamp && change < 0 && water != null && wetBlocks != null
                                && (rampForecast != null || water.WetBlockNear(wetBlocks, RoadQuays.CellsPerBlock,
                                    cell.At, water.CellSizeMetres * WaterSpread.MaximumOverlandCells)))
                            {
                                // Share the pre-match forecast across the pass. RestoreWetCuts checks
                                // the combined terrain for any spill opened by the accepted cuts.
                                rampForecast ??= WaterSpread.Forecast(water, terrain.HeightAt, pieces, Width);
                                double surface = rampForecast.SurfaceAt(cell.At.X, cell.At.Z);
                                if (!double.IsNaN(surface))
                                    change = Math.Max(change, Math.Min(0, surface + ChannelGiveWay.FreeboardMetres + heightUnit - ground));
                            }
                            if (water != null && wetBlocks != null && change < 0
                                && water.WetBlockNear(wetBlocks, RoadQuays.CellsPerBlock, cell.At, WaterSpread.SeaReachMetres))
                            {
                                if (!waterFloors.TryGetValue(cell.Key, out double floor))
                                    waterFloors[cell.Key] = floor = RoadWaterClearance.RequiredHeight(water, cell.At);
                                // Keep existing freeboard where the ground can act as a bank.
                                if (ground >= floor) change = Math.Max(change, floor - ground);
                            }
                            double beforeRoads = original.HeightMetres(row, column);
                            if (keepFillFootprint && change > 0 && ground <= beforeRoads) continue;
                            double limit = beforeRoads + BridgeEmbankments.MaxFillRise - heightUnit;
                            if (change > 0) change = Math.Max(0, Math.Min(change, limit - ground));
                            if (change < -BridgeEmbankments.MaxFillRise) continue;
                            patch[cell.Key] = ground + change;
                            distance[cell.Key] = cell.Distance;
                        }
                    }
                    travelled += length;
                }
                // Grade and embankments share the same limit for terrain raised by the Roads Layer.
                var newFill = patch.Where(cell =>
                {
                    var (row, column) = cell.Key;
                    double ground = terrain.HeightMetres(row, column), before = original.HeightMetres(row, column);
                    return ground <= before && cell.Value > ground && cell.Value > before - heightUnit;
                }).Select(cell => cell.Key).ToArray();
                int fillSamples = newFill.Length;
                if (fillSamples > remainingFill)
                {
                    foreach (var cell in newFill) patch.Remove(cell);
                    fillSamples = 0;
                }
                if (patch.Count == 0) return;

                double Graded(int i, double t) => terrain.HeightWithPatch(RoadsFinish.PointAt(pieces[i], t), patch);
                double BeforeHump(int i) => Hump(t => Height(i, t));
                double AfterHump(int i) => Hump(t => Graded(i, t));
                if (run.Any(s => AfterHump(s.Index) > Math.Max(HumpMetres, BeforeHump(s.Index)) || !SafeSlope(s.Index))) return;

                bool SafeSlope(int index)
                {
                    RoadSubmission piece = pieces[index];
                    double max = Grade(piece);
                    for (int k = 1; k <= 16; k++)
                    {
                        double p = (k - 1) / 16d, t = k / 16d;
                        double length = Distance(RoadsFinish.PointAt(piece, p), RoadsFinish.PointAt(piece, t));
                        if (Math.Abs(Graded(index, t) - Graded(index, p)) > Math.Max(max * length, Math.Abs(Height(index, t) - Height(index, p)))) return false;
                    }
                    return true;
                }
                if (a.HasValue && b.HasValue)
                {
                    double firstGrade = GradeAway(a.Value, Graded), secondGrade = GradeAway(b.Value, Graded);
                    if (matchRamp)
                    {
                        if (Math.Abs(firstGrade + secondGrade) >= Math.Abs(Away(a.Value) + Away(b.Value)) || !SafeSlope(b.Value.Index)) return;
                        if (rampForecast != null && !KeepsHighwayFreeboard(patch, rampForecast)) return;
                    }
                    else if (Reverses(firstGrade, secondGrade)) return;
                }
                else if (AfterHump(run[0].Index) >= BeforeHump(run[0].Index)) return;
                foreach (var cell in patch)
                {
                    var (row, column) = cell.Key;
                    double before = terrain.HeightMetres(row, column);
                    if (cell.Value > before) terrain.RaiseTo(row, column, cell.Value);
                    else if (cell.Value < before)
                    {
                        var (x, z) = terrain.PositionOf(row, column);
                        // With only sea the spread model cannot carry a surface above zero. The
                        // separate shoreline floor already covers wave reach from the sea mask.
                        if (water != null && wetBlocks != null && (water.HasInlandWater || cell.Value < 0)
                            && water.WetBlockNear(wetBlocks, RoadQuays.CellsPerBlock, new RoadPoint(x, z),
                                water.CellSizeMetres * WaterSpread.MaximumOverlandCells))
                            if (!cuts.ContainsKey(cell.Key)) cuts.Add(cell.Key, before);
                        terrain.LowerTo(row, column, cell.Value);
                    }
                }
                remainingFill -= fillSamples;
                foreach (var part in run) groundChanged.Add(part.Index);
            }

            bool KeepsHighwayFreeboard(Dictionary<(int Row, int Column), double> patch, WaterSpreadResult forecast)
            {
                var (west, north) = terrain.PositionOf(patch.Keys.Min(p => p.Row), patch.Keys.Min(p => p.Column));
                var (east, south) = terrain.PositionOf(patch.Keys.Max(p => p.Row), patch.Keys.Max(p => p.Column));
                foreach (var (bounds, road) in highwayBounds.Value)
                {
                    if (bounds.MaxX < west || bounds.MinX > east || bounds.MaxZ < south || bounds.MinZ > north) continue;
                    int steps = Math.Max(16, (int)Math.Ceiling(RoadsFinish.LengthOf(road) / (terrain.GridSpacingMetres / 2)));
                    for (int i = 0; i <= steps; i++)
                    {
                        RoadPoint p = RoadsFinish.PointAt(road, i / (double)steps);
                        double floor = forecast.SurfaceAt(p.X, p.Z) + ChannelGiveWay.FreeboardMetres;
                        if (double.IsNaN(floor)) continue;
                        double graded = terrain.HeightWithPatch(p, patch);
                        if (graded < floor && graded < Ground(p)) return false;
                    }
                }
                return true;
            }

            void ProtectPoint(RoadPoint p, HashSet<(int, int)> cells)
            {
                var (row, col, _, _) = terrain.InterpolationCell(p);
                cells.Add((row, col));
                cells.Add((row + 1, col));
                cells.Add((row, col + 1));
                cells.Add((row + 1, col + 1));
            }

            IEnumerable<((int, int) Key, RoadPoint At, double Distance)> Cells(RoadPoint p, double radius)
            {
                var (r0, c0) = terrain.SampleOf(p.X - radius, p.Z + radius);
                var (r1, c1) = terrain.SampleOf(p.X + radius, p.Z - radius);
                for (int r = Math.Max(0, r0); r <= Math.Min(terrain.Resolution - 1, r1); r++)
                    for (int c = Math.Max(0, c0); c <= Math.Min(terrain.Resolution - 1, c1); c++)
                    {
                        var (x, z) = terrain.PositionOf(r, c);
                        var at = new RoadPoint(x, z);
                        double d = Distance(p, at);
                        if (d <= radius) yield return ((r, c), at, d);
                    }
            }

            void Add(string id, (int, bool) arm)
            {
                if (!joins.TryGetValue(id, out var list)) joins.Add(id, list = new List<(int, bool)>());
                list.Add(arm);
            }

        }

        internal static bool Reverses(double a, double b) => a * b > 0 && Math.Min(Math.Abs(a), Math.Abs(b)) > ReversalGrade;

        internal static double Hump(Func<double, double> height)
        {
            double low = Math.Min(height(0), height(1)), high = Math.Max(height(0), height(1)), hump = 0;
            for (int i = 1; i < 16; i++)
            {
                double h = height(i / 16d);
                hump = Math.Max(hump, Math.Max(h - high, low - h));
            }
            return hump;
        }

        private static bool Continues(RoadSubmission a, bool aStart, RoadSubmission b, bool bStart)
        {
            if (a.SourceId == b.SourceId) return true;
            RoadPoint p = aStart ? a.Start : a.End;
            RoadPoint x = RoadsFinish.PointAt(a, aStart ? 0.25 : 0.75), y = RoadsFinish.PointAt(b, bStart ? 0.25 : 0.75);
            return (x.X - p.X) * (y.X - p.X) + (x.Z - p.Z) * (y.Z - p.Z) < 0;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
