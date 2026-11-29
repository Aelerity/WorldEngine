using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    /// <summary>Raises low ground roads beside planned water without modifying their courses.</summary>
    internal static class RoadWaterClearance
    {
        internal const double SeaClearanceMetres = WaterSpread.SeaSurfaceMetres;
        private const double MaxRiseMetres = 3d;
        // Share the Roads Layer's 7 ha allowance for raised terrain with bridge approaches and channel banks.
        private const double MaxRaisedAreaSquareMetres = 70000d;
        internal const string Reason = "low ground beside planned water was raised to keep the road above the water";

        public static void Apply(RoadsPlan roads, RoadCatalogue catalogue, WaterPlan water, TerrainPlan terrain, TerrainPlan beforeRoads, List<ReportEntry> report)
        {
            if (!water.HasSea && !water.HasInlandWater) return;
            double step = terrain.GridSpacingMetres, sampleMargin = step * Math.Sqrt(2);
            int limit = RemainingFillSamples(terrain, beforeRoads);
            if (limit <= 0) return;
            bool[] wetBlocks = water.WetBlocks(RoadQuays.CellsPerBlock);
            var widths = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().WidthMeters / 2, StringComparer.Ordinal);
            var protectedRoads = NetworkCorridors.Curves("grade-separated roads", roads.Submissions
                .Where(s => !OnGround(s) || roads.SourceLevels.ContainsKey(s.SourceId))
                .Select(s => (s.Start, s.Control1, s.Control2, s.End, 2 * (HalfWidth(s) + sampleMargin))));
            var limits = new Dictionary<(int Row, int Column), double>();
            var proposals = new List<(string Feature, Dictionary<(int Row, int Column), double> Patch, double Benefit)>();
            var sites = roads.Submissions.Where(s => OnGround(s) && !roads.SourceLevels.ContainsKey(s.SourceId))
                .SelectMany(s => s.RetryParts.Count == 0 ? new[] { s } : s.RetryParts);
            foreach (RoadSubmission road in sites.Where(OnGround))
            {
                double width = HalfWidth(road.Planned);
                var targets = new List<(RoadPoint Point, double Height)>();
                bool clipped = false;
                foreach ((_, RoadPoint p, double nx, double nz) in RoadQuays.Sections(road, water, wetBlocks, width + WaterSpread.SeaReachMetres))
                {
                    foreach (RoadPoint q in RoadQuays.Across(p, nx, nz, width))
                    {
                        if (water.IsWaterAt(q.X, q.Z)) { clipped = true; break; }
                        double ground = terrain.HeightAt(q.X, q.Z);
                        double need = water.NearestInlandSurface(q.X, q.Z, WaterSpread.SeaReachMetres).Surface + ChannelGiveWay.FreeboardMetres;
                        if (ground < SeaClearanceMetres && water.HasSea && water.DistanceToSea(q.X, q.Z, WaterSpread.SeaReachMetres) <= WaterSpread.SeaReachMetres)
                            need = Math.Max(need, SeaClearanceMetres);
                        if (need > ground) targets.Add((q, need));
                    }
                    if (clipped) break;
                }
                if (clipped || targets.Count == 0) continue;
                var patch = new Dictionary<(int Row, int Column), double>();
                double benefit = 0;
                foreach ((RoadPoint p, double target) in targets)
                {
                    double deficit = target - terrain.HeightWithPatch(p, patch);
                    if (deficit <= 1e-8)
                    {
                        benefit++;
                        continue;
                    }
                    (int row, int col, double y, double x) = terrain.InterpolationCell(p);
                    var vertices = new[] { (row, col, (1 - y) * (1 - x)), (row, col + 1, (1 - y) * x),
                        (row + 1, col, y * (1 - x)), (row + 1, col + 1, y * x) };
                    double capacity = vertices.Sum(v => v.Item3 * Available(v.Item1, v.Item2));
                    if (capacity < deficit) continue;
                    double fraction = deficit / capacity;
                    foreach ((int r, int c, double weight) in vertices)
                    {
                        if (weight <= 0) continue;
                        double available = Available(r, c);
                        if (available > 0) patch[(r, c)] = Height(r, c) + fraction * available;
                    }
                    benefit++;

                    double Height(int r, int c) => patch.TryGetValue((r, c), out double h) ? h : terrain.HeightMetres(r, c);
                    double Available(int r, int c) => Math.Max(0, LimitAt(r, c) - Height(r, c));
                }
                if (benefit > 0 && patch.Count > 0) proposals.Add((road.Feature, patch, benefit / patch.Count));
            }
            var fill = new Dictionary<(int Row, int Column), double>();
            var changed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var proposal in proposals.OrderByDescending(p => p.Benefit))
            {
                int additional = proposal.Patch.Keys.Count(cell => !fill.ContainsKey(cell));
                if (fill.Count + additional > limit) continue;
                foreach (var sample in proposal.Patch)
                    fill[sample.Key] = fill.TryGetValue(sample.Key, out double previous) ? Math.Max(previous, sample.Value) : sample.Value;
                changed[proposal.Feature] = Reason;
            }
            foreach (var cell in fill) terrain.RaiseTo(cell.Key.Row, cell.Key.Column, cell.Value);
            Note(report, changed);

            double HalfWidth(RoadSubmission s) => widths.TryGetValue(s.PrefabId, out double half) ? half : 8d;

            double LimitAt(int row, int col)
            {
                var cell = (row, col);
                if (limits.TryGetValue(cell, out double limitAt)) return limitAt;
                (double x, double z) = terrain.PositionOf(row, col);
                double ground = terrain.HeightMetres(row, col);
                limitAt = water.IsWaterAt(x, z) || water.SupportsSeedBed(x, z, step)
                    || water.DistanceToDryChannel(x, z, sampleMargin) <= sampleMargin || protectedRoads.Contains(x, z)
                    ? ground : Math.Min(ground, beforeRoads.HeightMetres(row, col)) + MaxRiseMetres;
                return limits[cell] = limitAt;
            }
        }

        internal static double RequiredHeight(WaterPlan water, RoadPoint at)
        {
            double reach = WaterSpread.SeaReachMetres;
            double inland = water.HighestSurfaceAround(at.X, at.Z, reach) + ChannelGiveWay.FreeboardMetres;
            return water.HasSea && water.DistanceToSea(at.X, at.Z, reach) <= reach
                ? Math.Max(SeaClearanceMetres, inland) : inland;
        }

        internal static List<(RoadPoint At, double Floor)> RaiseSpillBanks(IReadOnlyList<RoadSubmission> roads, Func<RoadSubmission, double> width,
            WaterPlan water, WaterSpreadResult forecast, TerrainPlan terrain, TerrainPlan original, List<ReportEntry> report)
        {
            var banks = new Dictionary<RoadPoint, (double Target, int Samples, string Feature)>();
            foreach (RoadSubmission road in roads)
            {
                if (road.Level < 0) continue;
                int steps = Math.Max(1, (int)Math.Ceiling(RoadsFinish.LengthOf(road) / terrain.GridSpacingMetres));
                for (int i = 0; i <= steps; i++)
                {
                    double t = i / (double)steps;
                    RoadPoint p = RoadsFinish.PointAt(road, t);
                    double height = road.Level == 0 ? terrain.HeightAt(p.X, p.Z) : road.HeightAt(t);
                    if (!(forecast.SurfaceAt(p.X, p.Z) - height >= WaterSpread.WetMetres)
                        || forecast.BankAt(p.X, p.Z) is not { } bank) continue;
                    banks.TryGetValue(bank.At, out var was);
                    banks[bank.At] = (Math.Max(was.Samples == 0 ? double.NegativeInfinity : was.Target,
                        bank.Head + ChannelGiveWay.FreeboardMetres), was.Samples + 1, road.Feature);
                }
            }
            var roadBanks = new List<(RoadPoint, double)>();
            if (banks.Count == 0) return roadBanks;

            int left = RemainingFillSamples(terrain, original);
            double grid = terrain.GridSpacingMetres, unit = terrain.HeightScaleMetres / ushort.MaxValue;
            var roadFootprint = NetworkCorridors.Curves("road footprints beside water",
                roads.Select(s => (s.Start, s.Control1, s.Control2, s.End, width(s) + grid * Math.Sqrt(2))));
            var affected = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var bank in banks.OrderByDescending(b => b.Value.Samples))
            {
                RoadPoint p = bank.Key;
                double height = bank.Value.Target;
                if (left <= 0) break;
                if (water.DistanceToDryChannel(p.X, p.Z, grid) <= grid || terrain.HeightAt(p.X, p.Z) >= height) continue;
                if (roadFootprint.Contains(p.X, p.Z))
                {
                    // If the unflattened bank holds the water but the road footprint does not, bring
                    // that short road approach up to bank level using the road's grade limit.
                    if (terrain.HeightAt(p.X, p.Z) >= height - ChannelGiveWay.FreeboardMetres
                        && forecast.GroundAt(p.X, p.Z) < height - ChannelGiveWay.FreeboardMetres)
                        roadBanks.Add((p, height));
                    continue;
                }
                var (row, col, y, x) = terrain.InterpolationCell(p);
                var vertices = new List<(int Row, int Col, double Weight, double Room)>();
                Add(row, col, (1 - y) * (1 - x)); Add(row + 1, col, y * (1 - x));
                Add(row, col + 1, (1 - y) * x); Add(row + 1, col + 1, y * x);
                double rise = height + unit - terrain.HeightAt(p.X, p.Z);
                double room = vertices.Sum(v => v.Weight * v.Room);
                int newFill = vertices.Count(v => terrain.HeightMetres(v.Row, v.Col) <= original.HeightMetres(v.Row, v.Col));
                if (rise > room || newFill > left) continue;
                foreach (var v in vertices) terrain.RaiseTo(v.Row, v.Col, terrain.HeightMetres(v.Row, v.Col) + v.Room * rise / room);
                left -= newFill;
                affected[bank.Value.Feature] = "a low bank beside planned water was raised to keep spill off the road";

                void Add(int r, int c, double weight)
                {
                    double available = original.HeightMetres(r, c) + BridgeEmbankments.MaxFillRise - unit - terrain.HeightMetres(r, c);
                    if (weight <= 0 || available <= 0) return;
                    var (px, pz) = terrain.PositionOf(r, c);
                    if (water.IsWaterAt(px, pz) || roadFootprint.Contains(px, pz)) return;
                    vertices.Add((r, c, weight, available));
                }
            }
            Note(report, affected);
            return roadBanks;
        }

        internal static void Note(List<ReportEntry> report, Dictionary<string, string> changed)
        {
            if (changed.Count == 0) return;
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry entry = report[i];
                if (entry.Outcome == Outcome.Skipped || !changed.TryGetValue(entry.Feature, out string? reason)) continue;
                report[i] = new ReportEntry(entry.Outcome == Outcome.Built ? Outcome.Approximated : entry.Outcome,
                    entry.Feature, entry.Reason.Length == 0 ? reason : entry.Reason + "; " + reason, entry.Count);
            }
        }

        internal static int RemainingFillSamples(TerrainPlan terrain, TerrainPlan beforeRoads)
        {
            int remaining = (int)(MaxRaisedAreaSquareMetres / (terrain.GridSpacingMetres * terrain.GridSpacingMetres));
            byte[] ground = terrain.HeightsR16, before = beforeRoads.HeightsR16;
            for (int i = 0; i < ground.Length && remaining > 0; i += 2)
                if ((ground[i] | (ground[i + 1] << 8)) > (before[i] | (before[i + 1] << 8))) remaining--;
            return remaining;
        }

        internal static bool OnGround(RoadSubmission s) => s.Level == 0 && s.StartElevationMetres == 0 && s.EndElevationMetres == 0;
    }
}
