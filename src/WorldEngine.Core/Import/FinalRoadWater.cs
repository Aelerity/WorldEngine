using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    /// <summary>Protects land roads from shoreline wash and low banks on the final graded terrain.</summary>
    internal static class FinalRoadWater
    {
        // Coastal repairs can use their own allowance. Inland canals and rivers still share the
        // Roads Layer's 7 ha cap on fill, including the terrain already raised before this pass.
        private const double ShoreAreaSquareMetres = 40000d;
        private const double BankAreaSquareMetres = 10000d;
        private const double MaxShoreRise = 3d;
        private const double MaxShoalRise = 6d;
        private const double MaxBankRise = 3d;
        private const double SampleInterval = 7d;
        private const double ShoreTop = WaterSpread.SeaSurfaceMetres + WaterSpread.WetMetres;
        // At the sea edge the game interpolates water depth separately from terrain height. A
        // deep sea cell can therefore trip the depth test on land that is above sea level.
        private const double ShoalTop = -0.08d;
        private const double OutletGapMetres = 110d;
        private const double OutletReachMetres = 380d;
        private const double MaxOutletDrawdown = 2.5d;
        private const double ShortOutletMetres = 140d;
        private const double MaxDryOutletMetres = 220d;

        internal static void Apply(RoadsPlan roads, RoadCatalogue catalogue, WaterPlan water, TerrainPlan terrain,
            List<ReportEntry> report, CancellationToken token)
        {
            WaterSpreadResult? graded = water.RoadGradeForecast;
            TerrainPlan? beforeGrading = water.GroundBeforeRoadGrading;
            water.RoadGradeForecast = null;
            water.GroundBeforeRoadGrading = null;
            if (roads.Submissions.Count == 0 || (!water.HasSea && !water.HasInlandWater)) return;
            var width = ShapeModel.Widths(catalogue);
            double grid = terrain.GridSpacingMetres;
            double area = grid * grid;
            bool[] wetBlocks = water.WetBlocks(RoadQuays.CellsPerBlock);
            var piers = new HashSet<string>((roads.SourceDataset ?? roads.TilesDataset)?.Ways
                .Where(w => w.Tags.Any(t => t.Key == "man_made" && t.Value == "pier")).Select(RoadsLayer.SourceId)
                ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            bool MappedStructure(RoadSubmission s) => roads.SourceLevels.ContainsKey(s.SourceId) || piers.Contains(s.SourceId);
            var protectedRoads = new HashSet<RoadSubmission>(roads.Submissions
                .Where(s => MappedStructure(s) || !RoadWaterClearance.OnGround(s) || RunsOverSea(s)));
            var structures = NetworkCorridors.Curves("mapped decks and piers", protectedRoads
                .Select(s => (s.Start, s.Control1, s.Control2, s.End, width(s))));
            var limits = new Dictionary<(int Row, int Col), bool>();

            if (water.HasSea)
            {
                var coast = new Dictionary<(int Row, int Col), double>();
                var shoreline = new Dictionary<string, (double Length, double Rise)>(StringComparer.Ordinal);
                var candidates = new List<(RoadSubmission Road, double Length, int Hits, Dictionary<(int, int), double> Patch)>();
                foreach (RoadSubmission road in roads.Submissions)
                {
                    token.ThrowIfCancellationRequested();
                    if (protectedRoads.Contains(road)) continue;
                    double halfWidth = width(road) / 2d;
                    var patch = new Dictionary<(int Row, int Col), double>();
                    double length = RoadsFinish.LengthOf(road);
                    double sectionLength = length / Math.Max(1d, Math.Ceiling(length / 1.75d));
                    double affected = 0d;
                    var seaCells = new HashSet<RoadPoint>();
                    var atRisk = new List<RoadPoint>();
                    foreach ((_, RoadPoint p, double nx, double nz) in RoadQuays.Sections(road, water, wetBlocks, halfWidth + 2 * SampleInterval))
                    {
                        if (water.DistanceToSea(p.X, p.Z, halfWidth + 2 * SampleInterval) > halfWidth + 2 * SampleInterval) continue;
                        int before = atRisk.Count;
                        foreach (RoadPoint q in RoadQuays.Across(p, nx, nz, halfWidth))
                        {
                            if (water.DistanceToSea(q.X, q.Z, SampleInterval) > SampleInterval) continue;
                            var cells = WaterSamples(q).ToArray();
                            if (!(cells.Sum(s => s.Weight * SeaDepth(s.At, terrain.HeightAt)) >= WaterSpread.WetMetres)) continue;
                            atRisk.Add(q);
                            foreach (var s in cells) seaCells.Add(s.At);
                            if (!water.IsSeaAt(q.X, q.Z)) Support(q, ShoreTop, MaxShoreRise, coast, patch, DryLand);
                        }
                        if (atRisk.Count > before) affected += sectionLength;
                    }
                    foreach (RoadPoint q in seaCells)
                    {
                        if (water.IsSeaAt(q.X, q.Z))
                            Support(q, ShoalTop, MaxShoalRise, coast, patch, Shoal);
                        else
                            Support(q, ShoreTop, MaxShoreRise, coast, patch, DryLand);
                    }
                    if (patch.Count == 0) continue;
                    int dry = atRisk.Count(q => WaterSamples(q).Sum(s => s.Weight *
                        SeaDepth(s.At, (x, z) => terrain.HeightWithPatch(new RoadPoint(x, z), patch))) < WaterSpread.WetMetres);
                    if (dry > 0) candidates.Add((road, Math.Min(affected, length), dry, patch));
                }
                foreach (var candidate in candidates.OrderByDescending(c => c.Hits / (double)c.Patch.Count))
                {
                    if (!Add(coast, candidate.Patch, ShoreAreaSquareMetres)) continue;
                    string feature = candidate.Road.Feature;
                    shoreline.TryGetValue(feature, out var previous);
                    shoreline[feature] = (previous.Length + candidate.Length, Math.Max(previous.Rise, MaxRise(candidate.Patch)));
                }
                Write(coast);
                foreach (var strip in shoreline)
                    report.Add(new ReportEntry(Outcome.Approximated, "Sea", string.Format(CultureInfo.InvariantCulture,
                        "raised the shore beside {0} by up to {1:0.0} m along {2:0} m to keep water off the road",
                        strip.Key, strip.Value.Rise, strip.Value.Length)));

                double SeaDepth(RoadPoint q, Func<double, double, double> height) =>
                    water.DistanceToSea(q.X, q.Z, grid) <= grid ? Math.Max(0d, -height(q.X, q.Z)) : 0d;

                IEnumerable<(RoadPoint At, double Weight)> WaterSamples(RoadPoint q)
                {
                    double size = water.CellSizeMetres, half = water.MapSizeMetres * 0.5d;
                    double x = (q.X + half) / size - 0.5d, z = (half - q.Z) / size - 0.5d;
                    int row = (int)Math.Floor(z), col = (int)Math.Floor(x);
                    double columnWeight = x - col, rowWeight = z - row;
                    if (row >= 0 && col >= 0 && row + 1 < water.Resolution && col + 1 < water.Resolution)
                    {
                        yield return (water.CellCentre(row, col, water.Resolution), (1 - columnWeight) * (1 - rowWeight));
                        yield return (water.CellCentre(row, col + 1, water.Resolution), columnWeight * (1 - rowWeight));
                        yield return (water.CellCentre(row + 1, col, water.Resolution), (1 - columnWeight) * rowWeight);
                        yield return (water.CellCentre(row + 1, col + 1, water.Resolution), columnWeight * rowWeight);
                    }
                }
            }

            WaterBody[] channels = water.Bodies.Where(b => (b.Kind == WaterBodyKind.River || b.Kind == WaterBodyKind.Canal)
                && b.Sources.Count > 0 && b.Course.Count > 0).ToArray();
            if (channels.Length == 0) return;
            double sharedArea = beforeGrading == null ? BankAreaSquareMetres
                : Math.Min(BankAreaSquareMetres, area * RoadWaterClearance.RemainingFillSamples(terrain, beforeGrading));

            // A source still can escape a low or cut bank even when the road is outside the seed
            // mask. Follow the wet outline back to its first dry cell, rather than filling the
            // whole low area it reaches. Keep the bed, source, and outlet unmodified.
            var forecast = graded ?? WaterSpread.Forecast(water, terrain.HeightAt, roads.Submissions, width);
            var escapes = new Dictionary<RoadPoint, (double Head, int Hits)>();
            var fringe = new Dictionary<int, int>();
            foreach (RoadSubmission road in roads.Submissions)
            {
                token.ThrowIfCancellationRequested();
                if (road.Level < 0) continue;
                double halfWidth = width(road) / 2d;
                int n = Math.Max(1, (int)Math.Ceiling(RoadsFinish.LengthOf(road) / SampleInterval));
                for (int i = 0; i <= n; i++)
                {
                    double t = i / (double)n;
                    RoadPoint p = RoadsFinish.PointAt(road, t);
                    double height = road.Level == 0 ? terrain.HeightAt(p.X, p.Z) : road.HeightAt(t);
                    bool besideChannel = !protectedRoads.Contains(road) && water.InlandSeedAt(p.X, p.Z) < 0;
                    WaterSpread.ForCells(water, p, halfWidth + SampleInterval, cell =>
                    {
                        if (!forecast.WetsOutlineAt(cell, height)) return;
                        if (besideChannel && !float.IsNaN(water.SeedSurfaceAtCell(cell)))
                        {
                            fringe.TryGetValue(cell, out int hits);
                            fringe[cell] = hits + 1;
                        }
                        if (forecast.BankAt(cell) is not { } bank || bank.Head <= 0) return;
                        escapes.TryGetValue(bank.At, out var already);
                        escapes[bank.At] = (Math.Max(already.Head, bank.Head), already.Hits + 1);
                    });
                }
            }

            var footprints = NetworkCorridors.Curves("roads beside channels", roads.Submissions
                .Select(s => (s.Start, s.Control1, s.Control2, s.End, Math.Max(0d, width(s) - 6d))));
            var sources = water.Bodies.SelectMany(b => b.Sources).ToArray();
            var monitored = new HashSet<int>(water.Bodies.SelectMany(b => b.CheckPoints.Select(p => water.InlandSeedAt(p.X, p.Z))));
            var banks = new Dictionary<(int Row, int Col), double>();
            var removed = new HashSet<int>();
            var bankReport = new Dictionary<WaterBody, (int Cells, double Rise)>();
            foreach (var escape in escapes.OrderByDescending(p => p.Value.Hits))
            {
                RoadPoint at = escape.Key;
                if (footprints.Contains(at.X, at.Z)) continue;
                var (channel, distance) = channels.Select(b => (b, DistanceToCourse(at, b.Course))).OrderBy(pair => pair.Item2).First();
                if (distance > 4 * water.CellSizeMetres) continue;
                double crest = escape.Value.Head + ChannelGiveWay.FreeboardMetres;
                double limit = BankBudget(channel);
                if (limit < area) continue;
                var patch = new Dictionary<(int Row, int Col), double>();
                Support(at, crest, MaxBankRise, banks, patch, (r, c) => BankLand(r, c) && WithinFillRise(channel, r, c, crest));
                if (patch.Count == 0 || terrain.HeightWithPatch(at, patch) < crest - 1e-6 || !Add(banks, patch, limit)) continue;
                bankReport.TryGetValue(channel, out var previous);
                bankReport[channel] = (previous.Cells + 1, Math.Max(previous.Rise, MaxRise(patch)));
            }
            foreach (int cell in fringe.Keys.OrderByDescending(c => fringe[c]))
            {
                if (monitored.Contains(cell) || !HasWetInterior(cell)) continue;
                RoadPoint at = water.CellCentre(cell / water.Resolution, cell % water.Resolution, water.Resolution);
                var (channel, distance) = channels.Select(b => (b, DistanceToCourse(at, b.Course))).OrderBy(pair => pair.Item2).First();
                // Work only on a side of a channel, never through its centre or across its outlet.
                if (distance < water.CellSizeMetres || distance > 3 * water.CellSizeMetres
                    || sources.Any(s => Distance(at, s.X, s.Z) <= s.RadiusMetres + water.CellSizeMetres)
                    || water.Bodies.Any(b => b.Kind == WaterBodyKind.Lake && b.CheckPoints.Any(p =>
                        Distance(at, p.X, p.Z) <= 3 * water.CellSizeMetres))) continue;
                double crest = water.SeedSurfaceAtCell(cell) + ChannelGiveWay.FreeboardMetres;
                double limit = BankBudget(channel);
                if (limit < area) continue;
                var patch = new Dictionary<(int Row, int Col), double>();
                var reclaimed = new HashSet<int> { cell };
                Support(at, crest, MaxBankRise, banks, patch, (r, c) =>
                {
                    var (x, z) = terrain.PositionOf(r, c);
                    return !water.IsSeaAt(x, z) && !water.SupportsSeedBed(x, z, grid, reclaimed)
                        && water.DistanceToDryChannel(x, z, grid) > grid && !structures.Contains(x, z) && WithinFillRise(channel, r, c, crest);
                });
                if (patch.Count == 0 || terrain.HeightWithPatch(at, patch) < crest - 1e-6 || !Add(banks, patch, limit)) continue;
                removed.Add(cell);
                bankReport.TryGetValue(channel, out var previous);
                bankReport[channel] = (previous.Cells + 1, Math.Max(previous.Rise, MaxRise(patch)));
            }
            Write(banks);
            water.Reclaim(new HashSet<(int, int)>(), removed);
            foreach (var bank in bankReport)
                report.Add(new ReportEntry(Outcome.Approximated, bank.Key.Feature, string.Format(CultureInfo.InvariantCulture,
                    "raised low banks by up to {0:0.0} m along about {1:0} m to keep creek water from spilling onto roads",
                    bank.Value.Rise, bank.Value.Cells * water.CellSizeMetres)));

            // A lower reach across a culvert can count as an outlet in the mapped river network,
            // even when the game has no open path for water to get there. End the seed water before
            // that gap if it clears the spill and preserves the upstream reach.
            foreach (WaterBody channel in channels)
            {
                var end = channel.Course[channel.Course.Count - 1];
                var at = new RoadPoint(end.X, end.Z);
                double backup = forecast.SurfaceAt(end.X, end.Z) - end.SurfaceMetres;
                if (!(backup >= ChannelGiveWay.FreeboardMetres) || !NearRoadOutlet(at)) continue;
                bool lowerReach = water.Bodies.Any(b =>
                {
                    if (b == channel || b.Feature != channel.Feature || b.Course.Count == 0) return false;
                    CoursePoint start = b.Course[0];
                    double gap = Distance(at, start.X, start.Z);
                    return start.SurfaceMetres + 0.5d < end.SurfaceMetres && gap >= 2 * water.CellSizeMetres && gap <= OutletGapMetres;
                });
                if (!lowerReach) continue;
                bool dried = false;
                foreach (double reach in new[] { ShortOutletMetres, MaxDryOutletMetres })
                {
                    if (!water.TryDryOutlet(channel, end, reach, ClearsOutlet)) continue;
                    report.Add(new ReportEntry(Outcome.Approximated, channel.Feature, string.Format(CultureInfo.InvariantCulture,
                        "kept the creek wet upstream and left the carved channel dry within {0:0} m of the blocked culvert to prevent water backing up onto the roads", reach)));
                    dried = true;
                    break;
                }
                if (!dried)
                {
                    double drop = water.LowerOutlet(channel, end, Math.Min(backup, MaxOutletDrawdown), OutletReachMetres, terrain);
                    if (drop > 0d)
                        report.Add(new ReportEntry(Outcome.Approximated, channel.Feature, string.Format(CultureInfo.InvariantCulture,
                            "lowered the water by up to {0:0.0} m within {1:0} m of the blocked outlet to reduce spill toward the roads", drop, OutletReachMetres)));
                }

                bool ClearsOutlet()
                {
                    token.ThrowIfCancellationRequested();
                    var trial = WaterSpread.Forecast(water, terrain.HeightAt, roads.Submissions, width);
                    return double.IsNaN(trial.SurfaceAt(at.X, at.Z)) && escapes.Keys.All(p =>
                        Distance(at, p.X, p.Z) > 8 * water.CellSizeMetres || double.IsNaN(trial.SurfaceAt(p.X, p.Z)));
                }
            }

            bool NearRoadOutlet(RoadPoint at)
            {
                double reach = 2 * water.CellSizeMetres;
                return footprints.Contains(at.X, at.Z) || footprints.Contains(at.X - reach, at.Z)
                    || footprints.Contains(at.X + reach, at.Z) || footprints.Contains(at.X, at.Z - reach)
                    || footprints.Contains(at.X, at.Z + reach)
                    || escapes.Keys.Any(p => Distance(at, p.X, p.Z) <= OutletGapMetres);
            }

            bool HasWetInterior(int cell)
            {
                int n = water.Resolution, row = cell / n, col = cell % n;
                int depth = (int)Math.Ceiling(Water.InlandWater.MinimumChannelWidth / water.CellSizeMetres);
                return Toward(0, 1) || Toward(0, -1) || Toward(1, 0) || Toward(-1, 0);

                bool Toward(int dr, int dc)
                {
                    if (Wet(row - dr, col - dc)) return false;
                    for (int i = 1; i <= depth; i++)
                        for (int side = -1; side <= 1; side++)
                            if (!Wet(row + i * dr + side * dc, col + i * dc + side * dr)) return false;
                    return true;
                }

                bool Wet(int r, int c) => r >= 0 && r < n && c >= 0 && c < n
                    && !float.IsNaN(water.SeedSurfaceAtCell(r * n + c)) && !removed.Contains(r * n + c);
            }

            bool RunsOverSea(RoadSubmission road)
            {
                if (!water.HasSea) return false;
                int n = Math.Max(1, (int)Math.Ceiling(RoadsFinish.LengthOf(road) / Math.Min(SampleInterval, grid)));
                for (int i = 0; i <= n; i++)
                {
                    RoadPoint p = RoadsFinish.PointAt(road, i / (double)n);
                    if (water.IsSeaAt(p.X, p.Z)) return true;
                }
                return false;
            }

            bool DryLand(int r, int c)
            {
                if (limits.TryGetValue((r, c), out bool okay)) return okay;
                (double x, double z) = terrain.PositionOf(r, c);
                return limits[(r, c)] = !water.IsWaterAt(x, z) && !water.SupportsSeedBed(x, z, grid)
                    && water.DistanceToDryChannel(x, z, grid) > grid && !structures.Contains(x, z);
            }

            bool Shoal(int r, int c)
            {
                (double x, double z) = terrain.PositionOf(r, c);
                return water.IsSeaAt(x, z) && water.SeaPenetration(x, z, SampleInterval + 2 * grid) <= SampleInterval + 2 * grid
                    && !water.SupportsSeedBed(x, z, grid) && !structures.Contains(x, z);
            }

            bool BankLand(int r, int c)
            {
                (double x, double z) = terrain.PositionOf(r, c);
                return DryLand(r, c) && !footprints.Contains(x, z)
                    && !sources.Any(s => Math.Abs(x - s.X) < grid && Math.Abs(z - s.Z) < grid);
            }

            // River bodies with outside check points are the narrow creeks carved by the Water Layer.
            bool CoastalCreek(WaterBody channel) =>
                water.HasSea && channel.Kind == WaterBodyKind.River && channel.OutsidePoints.Count > 0;

            double BankBudget(WaterBody channel) => CoastalCreek(channel) ? BankAreaSquareMetres : sharedArea;

            bool WithinFillRise(WaterBody channel, int row, int col, double target) =>
                CoastalCreek(channel) || beforeGrading == null || target <= beforeGrading.HeightMetres(row, col)
                    + BridgeEmbankments.MaxFillRise - terrain.HeightScaleMetres / ushort.MaxValue;

            void Support(RoadPoint p, double crest, double rise, Dictionary<(int, int), double> prior,
                Dictionary<(int, int), double> patch, Func<int, int, bool> allow)
            {
                var (r, c, _, _) = terrain.InterpolationCell(p);
                Put(r, c); Put(r, c + 1); Put(r + 1, c); Put(r + 1, c + 1);

                void Put(int row, int column)
                {
                    var key = (row, column);
                    double ground = terrain.HeightMetres(row, column);
                    if (ground >= crest || (prior.TryGetValue(key, out double h) && h >= crest) || !allow(row, column)) return;
                    if (crest - ground <= rise) patch[key] = Math.Max(crest, patch.TryGetValue(key, out h) ? h : ground);
                }
            }

            bool Add(Dictionary<(int, int), double> target, Dictionary<(int, int), double> patch, double cap)
            {
                if ((target.Count + patch.Keys.Count(c => !target.ContainsKey(c))) * area > cap) return false;
                foreach (var cell in patch)
                    target[cell.Key] = target.TryGetValue(cell.Key, out double h) ? Math.Max(h, cell.Value) : cell.Value;
                return true;
            }

            void Write(Dictionary<(int, int), double> patch)
            {
                foreach (var cell in patch) terrain.RaiseTo(cell.Key.Item1, cell.Key.Item2, cell.Value);
            }

            double MaxRise(Dictionary<(int, int), double> patch) =>
                patch.Max(cell => cell.Value - terrain.HeightMetres(cell.Key.Item1, cell.Key.Item2));
        }

        private static double DistanceToCourse(RoadPoint p, IReadOnlyList<CoursePoint> course)
        {
            double best = double.PositiveInfinity;
            for (int i = 0; i < course.Count; i++)
            {
                CoursePoint a = course[i], b = course[Math.Min(i + 1, course.Count - 1)];
                double dx = b.X - a.X, dz = b.Z - a.Z;
                double along = ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / Math.Max(1e-9, dx * dx + dz * dz);
                double t = Math.Max(0d, Math.Min(1d, along));
                double x = p.X - a.X - dx * t, z = p.Z - a.Z - dz * t;
                best = Math.Min(best, x * x + z * z);
            }
            return Math.Sqrt(best);
        }

        private static double Distance(RoadPoint p, double x, double z)
        {
            double dx = p.X - x, dz = p.Z - z;
            return Math.Sqrt(dx * dx + dz * dz);
        }
    }
}
