using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Trees;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Import
{
    internal static class RoadQuays
    {
        internal const double MarginMetres = 2d;
        internal const double SeaSetbackMetres = 6d;
        internal const string Reason = "a narrow quay at the road edge keeps its outline above the planned water";
        private const double SampleMetres = 1.75d;
        private const double EndGrade = 0.25d;
        private const double MaxRaisedMetres = 9d;
        internal const int CellsPerBlock = 8;

        private sealed class Strip
        {
            public readonly Dictionary<(int Row, int Column), double> Heights = new Dictionary<(int, int), double>();
            public readonly HashSet<(int Row, int Column)> Sea = new HashSet<(int, int)>();
            public readonly HashSet<int> Inland = new HashSet<int>();
        }

        public static void Apply(RoadsPlan roads, RoadCatalogue catalogue, WaterPlan water, TerrainPlan terrain, TerrainPlan beforeRoads, List<ReportEntry> report)
        {
            if (water.SeaResolution == 0 && !water.HasInlandWater) return;
            int remaining = RoadWaterClearance.RemainingFillSamples(terrain, beforeRoads);
            if (remaining <= 0) return;
            bool[] wetBlocks = water.WetBlocks(CellsPerBlock);
            var widths = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().WidthMeters / 2d, StringComparer.Ordinal);
            var protectedRoads = new HashSet<RoadSubmission>(roads.Submissions.Where(s => !RoadWaterClearance.OnGround(s)
                || roads.SourceLevels.ContainsKey(s.SourceId) || CentresInWater(s)));
            var guard = NetworkCorridors.Curves("bridges, tunnels and water crossings", protectedRoads.Select(s =>
                (s.Start, s.Control1, s.Control2, s.End, 2 * HalfWidth(s))));
            var protectedSeeds = new HashSet<int>(water.Bodies.SelectMany(b => b.Sources.Select(s => water.InlandSeedAt(s.X, s.Z))
                .Concat(b.CheckPoints.Select(p => water.InlandSeedAt(p.X, p.Z)))));
            var candidates = new List<(RoadSubmission Site, Strip Strip, double Benefit)>();
            double pixelArea = water.SeaResolution == 0 ? 0 : Math.Pow(water.MapSizeMetres / water.SeaResolution, 2);
            double cellArea = water.CellSizeMetres * water.CellSizeMetres;
            foreach (RoadSubmission parent in roads.Submissions)
            {
                if (protectedRoads.Contains(parent)) continue;
                IEnumerable<RoadSubmission> sites = parent.RetryParts.Count > 0 ? parent.RetryParts : new[] { parent };
                foreach (RoadSubmission site in sites.Where(RoadWaterClearance.OnGround))
                    if (Propose(site, HalfWidth(parent)) is Strip strip)
                        candidates.Add((site, strip, (strip.Sea.Count * pixelArea + strip.Inland.Count * cellArea) / strip.Heights.Count));
            }

            var changed = new Dictionary<string, string>(StringComparer.Ordinal);
            var used = new HashSet<(int Row, int Column)>();
            foreach (var candidate in candidates.OrderByDescending(c => c.Benefit))
            {
                Strip strip = candidate.Strip;
                int additional = strip.Heights.Keys.Count(p => !used.Contains(p));
                if (additional > remaining || !LeavesChannel(strip.Inland)) continue;
                water.Reclaim(strip.Sea, strip.Inland);
                foreach (var cell in strip.Heights) terrain.RaiseTo(cell.Key.Row, cell.Key.Column, cell.Value);
                used.UnionWith(strip.Heights.Keys);
                remaining -= additional;
                changed[candidate.Site.Feature] = Reason;
            }
            RoadWaterClearance.Note(report, changed);

            Strip? Propose(RoadSubmission road, double halfWidth)
            {
                int intervals = Intervals(road);
                double along = RoadsFinish.LengthOf(road) / intervals;
                double width = halfWidth + MarginMetres;
                // A full terrain sample is needed to replace a seeded water cell. Larger water cells cannot make a narrow quay.
                bool inlandFits = water.CellSizeMetres <= 7d;
                var sections = new List<(int Index, RoadPoint[] Points, double Surface, bool Sea, bool Inland)>();
                foreach ((int i, RoadPoint p, double nx, double nz) in Sections(road, water, wetBlocks, width))
                {
                    var pavement = Across(p, nx, nz, halfWidth);
                    bool sea = water.SeaResolution != 0 && pavement.Any(q => water.IsSeaAt(q.X, q.Z));
                    bool inland = inlandFits && pavement.Any(q => water.InlandSeedAt(q.X, q.Z) >= 0);
                    if (!sea && !inland) continue;
                    if (sea && inland) return null;
                    double surface = sea ? 0 : pavement.Select(q => water.SeedSurfaceAt(q.X, q.Z)).Where(s => !double.IsNaN(s)).Max();
                    // Fill the wet side and the shoulder tying it back to dry land. The rest of the road keeps its own grade.
                    RoadPoint[] bank = Across(p, nx, nz, width).Where(q => (sea ? water.DistanceToSea(q.X, q.Z, MarginMetres)
                        : water.NearestInlandSurface(q.X, q.Z, MarginMetres).Distance) <= MarginMetres).ToArray();
                    sections.Add((i, bank, surface, sea, inland));
                }
                if (sections.Count == 0 || (sections.Any(s => s.Sea) && sections.Any(s => s.Inland))) return null;

                var strip = new Strip();
                foreach (var section in sections)
                    foreach (RoadPoint q in section.Points)
                    {
                        if (guard.Contains(q.X, q.Z)) return null;
                        if (section.Sea)
                            foreach (var pixel in water.SeaPixelsNear(q.X, q.Z, SampleMetres / 4))
                            {
                                if (!FitsSea(pixel)) return null;
                                strip.Sea.Add(pixel);
                            }
                        else if (water.InlandSeedAt(q.X, q.Z) is int seed && seed >= 0)
                            strip.Inland.Add(seed);
                    }
                if (!LeavesChannel(strip.Inland)) return null;

                var wetSections = new HashSet<int>(sections.Select(s => s.Index));
                foreach (var section in sections)
                {
                    double target = section.Surface + (section.Sea ? RoadWaterClearance.SeaClearanceMetres : ChannelGiveWay.FreeboardMetres);
                    foreach (RoadPoint point in section.Points)
                        Support(point, target, section.Sea, taper: false);
                    // Carry the top back into dry land at the ends of the clipped part.
                    int steps = Math.Min(intervals, (int)Math.Ceiling(8 / Math.Max(0.01, along)));
                    foreach (int end in new[] { section.Index - 1, section.Index + 1 })
                    {
                        if (wetSections.Contains(end)) continue;
                        int direction = Math.Sign(end - section.Index);
                        RoadPoint from = RoadsFinish.PointAt(road, section.Index / (double)intervals);
                        for (int k = 1; k <= steps; k++)
                        {
                            int at = section.Index + k * direction;
                            if (at < 0 || at > intervals) break;
                            RoadPoint to = RoadsFinish.PointAt(road, at / (double)intervals);
                            foreach (RoadPoint point in section.Points)
                                Support(new RoadPoint(point.X + to.X - from.X, point.Z + to.Z - from.Z), target - k * along * EndGrade,
                                    section.Sea, taper: true);
                        }
                    }
                }
                foreach (var section in sections)
                {
                    double target = section.Surface + (section.Sea ? RoadWaterClearance.SeaClearanceMetres : ChannelGiveWay.FreeboardMetres);
                    if (section.Points.Any(p => terrain.HeightWithPatch(p, strip.Heights) + 1e-8 < target)) return null;
                }
                strip.Sea.RemoveWhere(pixel =>
                    terrain.HeightWithPatch(water.CellCentre(pixel.Row, pixel.Column, water.SeaResolution), strip.Heights) <= 0);
                return strip.Heights.Count > 0 && (strip.Sea.Count > 0 || strip.Inland.Count > 0) ? strip : null;

                void Support(RoadPoint p, double target, bool sea, bool taper)
                {
                    (int row, int column, double y, double x) = terrain.InterpolationCell(p);
                    Put(row, column, (1 - y) * (1 - x)); Put(row, column + 1, (1 - y) * x);
                    Put(row + 1, column, y * (1 - x)); Put(row + 1, column + 1, y * x);

                    void Put(int r, int c, double weight)
                    {
                        if (weight <= 0 || terrain.HeightMetres(r, c) >= target
                            || target > beforeRoads.HeightMetres(r, c) + MaxRaisedMetres - terrain.HeightScaleMetres / ushort.MaxValue) return;
                        (double lx, double lz) = terrain.PositionOf(r, c);
                        if (guard.Contains(lx, lz) || water.DistanceToDryChannel(lx, lz, terrain.GridSpacingMetres) <= terrain.GridSpacingMetres
                            || water.SupportsSeedBed(lx, lz, terrain.GridSpacingMetres, strip.Inland)) return;
                        if (water.IsSeaAt(lx, lz))
                        {
                            if (!sea || taper) return;
                            var pixel = water.SeaPixelAt(lx, lz);
                            if (!FitsSea(pixel)) return;
                            strip.Sea.Add(pixel);
                        }
                        else if (water.InlandSeedAt(lx, lz) is int seed && seed >= 0 && (taper || !strip.Inland.Contains(seed))) return;
                        var cell = (r, c);
                        if (!strip.Heights.TryGetValue(cell, out double old) || target > old) strip.Heights[cell] = target;
                    }
                }

                bool FitsSea((int Row, int Column) pixel)
                {
                    RoadPoint p = water.CellCentre(pixel.Row, pixel.Column, water.SeaResolution);
                    double corner = water.MapSizeMetres / water.SeaResolution / Math.Sqrt(2);
                    return !guard.Contains(p.X, p.Z) && water.SeaPenetration(p.X, p.Z, SeaSetbackMetres) + corner <= SeaSetbackMetres;
                }
            }

            bool LeavesChannel(HashSet<int> cut)
            {
                int n = water.Resolution, width = (int)Math.Ceiling(InlandWater.MinimumChannelWidth / water.CellSizeMetres);
                foreach (int seed in cut)
                {
                    int r = seed / n, c = seed % n;
                    if (protectedSeeds.Contains(seed) || !(OpenBank(1, 0) || OpenBank(-1, 0) || OpenBank(0, 1) || OpenBank(0, -1))) return false;

                    bool OpenBank(int dr, int dc)
                    {
                        if (Seed(r - dr, c - dc)) return false;
                        for (int i = 1; i <= width; i++)
                            for (int side = -1; side <= 1; side++)
                                if (!Wet(r + i * dr + side * dc, c + i * dc + side * dr)) return false;
                        return true;
                    }
                }
                return true;

                bool Seed(int r, int c)
                {
                    if (r < 0 || c < 0 || r >= n || c >= n) return false;
                    RoadPoint p = water.CellCentre(r, c, n);
                    return water.InlandSeedAt(p.X, p.Z) >= 0;
                }

                bool Wet(int r, int c) => Seed(r, c) && !cut.Contains(r * n + c);
            }

            bool CentresInWater(RoadSubmission s)
            {
                int n = Intervals(s);
                for (int i = 0; i <= n; i++)
                {
                    RoadPoint p = RoadsFinish.PointAt(s, i / (double)n);
                    if (water.IsWaterAt(p.X, p.Z)) return true;
                }
                return false;
            }

            double HalfWidth(RoadSubmission s) => widths.TryGetValue(s.PrefabId, out double w) ? w : 8d;
        }

        private static int Intervals(RoadSubmission s) => Math.Max(1, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / SampleMetres));

        internal static IEnumerable<(int Index, RoadPoint Point, double NX, double NZ)> Sections(RoadSubmission road, WaterPlan water, bool[] wetBlocks, double reach)
        {
            int intervals = Intervals(road);
            for (int i = 0; i <= intervals; i++)
            {
                RoadPoint p = RoadsFinish.PointAt(road, i / (double)intervals);
                if (!water.WetBlockNear(wetBlocks, CellsPerBlock, p, reach + water.CellSizeMetres)) continue;
                RoadPoint a = RoadsFinish.PointAt(road, Math.Max(0, i - 1) / (double)intervals);
                RoadPoint b = RoadsFinish.PointAt(road, Math.Min(intervals, i + 1) / (double)intervals);
                double dx = b.X - a.X, dz = b.Z - a.Z, length = Math.Sqrt(dx * dx + dz * dz);
                if (length > 0) yield return (i, p, dz / length, -dx / length);
            }
        }

        internal static RoadPoint[] Across(RoadPoint p, double nx, double nz, double width)
        {
            int n = Math.Max(1, (int)Math.Ceiling(width / SampleMetres));
            return Enumerable.Range(-n, 2 * n + 1).Select(i => new RoadPoint(p.X + nx * i * width / n, p.Z + nz * i * width / n)).ToArray();
        }
    }
}
