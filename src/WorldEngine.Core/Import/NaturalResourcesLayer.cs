using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Ground;
using WorldEngine.Core.Resources;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The Natural resources Layer, planned last: fertile land from the Ground Layer's cropland,
    /// forest from the planted trees, ore and oil from the USGS mineral records where the place is
    /// in the USA, groundwater under and beside mapped inland water and wetland. Every resource is
    /// an approximation of the real one and is reported so; one that cannot be planned leaves the
    /// others and is reported with its reason.
    /// </summary>
    internal static class NaturalResourcesLayer
    {
        public static async Task<NaturalResourcesPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source,
            IProgress<string>? progress, List<ReportEntry> report, CancellationToken token, WaterPlan? water, GroundPlan? ground, TreesPlan? trees, List<string> notes)
        {
            int n = request.ResourceCellsPerSide;
            double size = context.GeometryProfile.Cs2WidthMeters, cell = size / n;
            double cellKm2 = cell * cell / 1e6;

            // Fertile land: the share of cropland in each cell, from the Ground Layer's classes. When
            // that Layer is unchecked its classification is planned here from the same sources.
            ushort[]? fertility = null;
            if (ground == null)
            {
                progress?.Report("Natural resources: reading the land cover for fertile land");
                var groundReport = new List<ReportEntry>();
                ground = await GroundLayer.PlanAsync(request, context, source, progress, groundReport, token, water, new List<string>()).ConfigureAwait(false);
                if (ground == null)
                    report.Add(new ReportEntry(Outcome.Skipped, "Fertile land", "no land cover could be read, so the game's own fertile land is left: "
                        + string.Join("; ", groundReport.ConvertAll(e => e.Reason))));
            }
            if (ground != null)
            {
                progress?.Report("Natural resources: fertile land");
                fertility = Fertility(ground, water, n, size);
                int cells = NaturalResourcesPlan.CellsWith(fertility);
                if (cells == 0) report.Add(new ReportEntry(Outcome.Skipped, "Fertile land", "no cropland within the map: none placed"));
                else report.Add(new ReportEntry(Outcome.Approximated, "Fertile land", Km2(cells * cellKm2) + " in " + Cells(cells, cell)
                    + ", each as fertile as its share of cropland (ESA WorldCover and OpenStreetMap farmland); none on water; "
                    + Km2(FullCells(fertility) * cellKm2) + " as fully fertile land, the area the game's resource panel shows", cells));
            }

            // Ore and oil: the USGS mineral records, in the USA only.
            ushort[]? ore = null, oil = null;
            Wgs84Coordinate centre = context.CenterWgs84;
            if (!MineralRecords.InUsa(centre.LatitudeDegrees, centre.LongitudeDegrees))
            {
                ore = new ushort[n * n];
                oil = new ushort[n * n];
                foreach (string name in new[] { "Ore", "Oil" })
                    report.Add(new ReportEntry(Outcome.Skipped, name, "deposits come from the USGS mineral records, which cover the USA; for this place there is no free worldwide source: none placed"));
            }
            else
            {
                IReadOnlyList<MineralRecord>? records = null;
                try
                {
                    progress?.Report("Natural resources: downloading the USGS mineral records");
                    records = await MineralRecords.ReadAsync(context, source, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
                {
                    foreach (string name in new[] { "Ore", "Oil" })
                        report.Add(new ReportEntry(Outcome.Skipped, name, "the USGS mineral records could not be read, so the game's own " + name.ToLowerInvariant() + " is left (" + ex.Message + ")"));
                }
                if (records != null)
                {
                    var onMap = new List<(MineralRecord Record, double X, double Z)>();
                    int foreign = 0;
                    foreach (MineralRecord record in records)
                    {
                        Cs2HorizontalCoordinate p = context.RealToCS2(new Wgs84Coordinate(record.Latitude, record.Longitude));
                        if (Index(p.X, p.Z, size / 2, cell, n) < 0) continue;
                        if (!record.InUsa) { foreign++; continue; }
                        onMap.Add((record, p.X, p.Z));
                    }
                    if (foreign > 0) report.Add(new ReportEntry(Outcome.Skipped, "Mineral records outside the USA", "only US records are used: none placed", foreign));
                    double radius = Math.Max(cell / 2, DepositRadiusMetres * context.HorizontalScale);
                    ore = Deposits(onMap.Where(d => d.Record.HasOre), n, size, radius);
                    oil = Deposits(onMap.Where(d => d.Record.HasOil), n, size, radius);
                    ReportDeposits(report, notes, "Ore", ore, onMap.Where(d => d.Record.HasOre).Select(d => d.Record).ToList(), cellKm2, radius,
                        "; sand, gravel and stone quarries count, as the game mines them from ore", "the USGS mineral records list no deposit within the map: none placed");
                    ReportDeposits(report, notes, "Oil", oil, onMap.Where(d => d.Record.HasOil).Select(d => d.Record).ToList(), cellKm2, radius,
                        "; only oil sands and oil-bearing rock are in these records, not oil fields", "the USGS mineral records list no oil-bearing deposit within the map (they do not record oil fields): none placed");
                }
            }

            // Forest: the game counts the planted trees; no cell is written for it.
            int forestCells = 0;
            if (trees == null)
                report.Add(new ReportEntry(Outcome.Skipped, "Forest", "the game makes forest from planted trees, and the Trees Layer "
                    + (request.Includes(Layer.Trees) ? "planted none (see its report)" : "is not checked") + ": none placed"));
            else if (trees.Count == 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Forest", "the Trees Layer plants no trees within the map: none placed"));
            else
            {
                var holds = new bool[n * n];
                for (int t = 0; t < trees.Count; t++)
                {
                    int i = Index(trees.X(t), trees.Z(t), size / 2, cell, n);
                    if (i >= 0) holds[i] = true;
                }
                foreach (bool h in holds) if (h) forestCells++;
                report.Add(new ReportEntry(Outcome.Approximated, "Forest", "the game counts the " + trees.Count.ToString("N0", CultureInfo.InvariantCulture)
                    + " planted trees as forest; they stand in " + forestCells.ToString("N0", CultureInfo.InvariantCulture) + " cells (" + Km2(forestCells * cellKm2) + ")", trees.Count));
            }

            // Groundwater: under and beside the mapped lakes, rivers, canals and wetland, none under the sea.
            ushort[]? groundWater = null;
            if (water == null)
                report.Add(new ReportEntry(Outcome.Skipped, "Groundwater", "it follows the mapped water, and the Water Layer "
                    + (request.Includes(Layer.Water) ? "could not be planned" : "is not checked") + ", so the game's own groundwater is left"));
            else
            {
                progress?.Report("Natural resources: groundwater");
                groundWater = GroundWater(water, ground, n, size);
                int cells = NaturalResourcesPlan.CellsWith(groundWater);
                if (cells == 0) report.Add(new ReportEntry(Outcome.Skipped, "Groundwater", "no lake, river, canal or wetland within the map: none placed"));
                else report.Add(new ReportEntry(Outcome.Approximated, "Groundwater", Km2(cells * cellKm2) + " in " + Cells(cells, cell)
                    + ": full under the mapped lakes, rivers, canals and wetland, less up to " + GroundWaterReach + " cells away, none under the sea", cells));
            }

            notes.Add("Grid " + n + " x " + n + " cells of " + cell.ToString("0.#", CultureInfo.InvariantCulture)
                + " m. Planned resources replace the game's own over the whole map; a resource that could not be planned leaves the game's own.");
            return new NaturalResourcesPlan(n, size, fertility, ore, oil, groundWater, trees?.Count ?? 0, forestCells);
        }

        /// <summary>Cells beyond the wet ones that still hold some groundwater, falling off evenly.</summary>
        private const int GroundWaterReach = 3;

        private static ushort[] GroundWater(WaterPlan water, GroundPlan? ground, int n, double size)
        {
            double half = size / 2, cell = size / n;
            var wet = new bool[n * n];
            var sea = new bool[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    double cx = -half + (x + 0.5) * cell, cz = -half + (y + 0.5) * cell;
                    if (water.IsSeaAt(cx, cz)) { sea[y * n + x] = true; continue; }
                    // Nine points per cell, so a canal narrower than a cell is still found.
                    for (int j = -1; j <= 1 && !wet[y * n + x]; j++)
                        for (int i = -1; i <= 1; i++)
                        {
                            double px = cx + i * cell / 3, pz = cz + j * cell / 3;
                            if (water.IsWaterAt(px, pz) && !water.IsSeaAt(px, pz)) { wet[y * n + x] = true; break; }
                        }
                }
            // Without a terrain plan there is no inland water mask: the bodies' sources and river
            // courses still say where the water is.
            foreach (WaterBody body in water.Bodies)
            {
                if (body.Kind == WaterBodyKind.Sea) continue;
                foreach (WaterSource s in body.Sources)
                {
                    double r = Math.Max(s.RadiusMetres, cell / 2);
                    int x0 = Math.Max(0, (int)Math.Floor((s.X - r + half) / cell)), x1 = Math.Min(n - 1, (int)Math.Floor((s.X + r + half) / cell));
                    int y0 = Math.Max(0, (int)Math.Floor((s.Z - r + half) / cell)), y1 = Math.Min(n - 1, (int)Math.Floor((s.Z + r + half) / cell));
                    for (int y = y0; y <= y1; y++)
                        for (int x = x0; x <= x1; x++)
                        {
                            double dx = -half + (x + 0.5) * cell - s.X, dz = -half + (y + 0.5) * cell - s.Z;
                            if (dx * dx + dz * dz <= r * r && !sea[y * n + x]) wet[y * n + x] = true;
                        }
                }
                foreach (CoursePoint p in body.Course)
                {
                    int index = Index(p.X, p.Z, half, cell, n);
                    if (index >= 0 && !sea[index]) wet[index] = true;
                }
            }
            if (ground != null)
                for (int r = 0; r < ground.Resolution; r++)
                    for (int c = 0; c < ground.Resolution; c++)
                    {
                        if (ground.ClassAt(r, c) != GroundClass.Wetland) continue;
                        (double gx, double gz) = ground.CellCentre(r, c);
                        int index = Index(gx, gz, half, cell, n);
                        if (index >= 0 && !sea[index]) wet[index] = true;
                    }

            // Distance in cells (chessboard) to the nearest wet cell, by two passes.
            const int far = int.MaxValue / 2;
            var distance = new int[n * n];
            for (int k = 0; k < distance.Length; k++) distance[k] = wet[k] ? 0 : far;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int d = distance[y * n + x];
                    if (x > 0) d = Math.Min(d, distance[y * n + x - 1] + 1);
                    if (y > 0)
                    {
                        d = Math.Min(d, distance[(y - 1) * n + x] + 1);
                        if (x > 0) d = Math.Min(d, distance[(y - 1) * n + x - 1] + 1);
                        if (x < n - 1) d = Math.Min(d, distance[(y - 1) * n + x + 1] + 1);
                    }
                    distance[y * n + x] = d;
                }
            for (int y = n - 1; y >= 0; y--)
                for (int x = n - 1; x >= 0; x--)
                {
                    int d = distance[y * n + x];
                    if (x < n - 1) d = Math.Min(d, distance[y * n + x + 1] + 1);
                    if (y < n - 1)
                    {
                        d = Math.Min(d, distance[(y + 1) * n + x] + 1);
                        if (x < n - 1) d = Math.Min(d, distance[(y + 1) * n + x + 1] + 1);
                        if (x > 0) d = Math.Min(d, distance[(y + 1) * n + x - 1] + 1);
                    }
                    distance[y * n + x] = d;
                }
            var amounts = new ushort[n * n];
            for (int k = 0; k < amounts.Length; k++)
                if (!sea[k] && distance[k] <= GroundWaterReach)
                    amounts[k] = (ushort)(NaturalResourcesPlan.MaximumAmount * (GroundWaterReach + 1 - distance[k]) / (GroundWaterReach + 1));
            return amounts;
        }

        /// <summary>Real-world radius of the patch a deposit record becomes; MRDS locations are often good to a few hundred metres.</summary>
        private const double DepositRadiusMetres = 300d;

        /// <summary>A patch of cells around each record: full where it was mined, half where it was only found; the larger where patches meet.</summary>
        private static ushort[] Deposits(IEnumerable<(MineralRecord Record, double X, double Z)> deposits, int n, double size, double radius)
        {
            var amounts = new ushort[n * n];
            double half = size / 2, cell = size / n;
            foreach ((MineralRecord record, double px, double pz) in deposits)
            {
                ushort amount = (ushort)(record.WasMined ? NaturalResourcesPlan.MaximumAmount : NaturalResourcesPlan.MaximumAmount / 2);
                int own = Index(px, pz, half, cell, n);
                if (own >= 0 && amounts[own] < amount) amounts[own] = amount;
                int x0 = Math.Max(0, (int)Math.Floor((px - radius + half) / cell)), x1 = Math.Min(n - 1, (int)Math.Floor((px + radius + half) / cell));
                int y0 = Math.Max(0, (int)Math.Floor((pz - radius + half) / cell)), y1 = Math.Min(n - 1, (int)Math.Floor((pz + radius + half) / cell));
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        double dx = -half + (x + 0.5) * cell - px, dz = -half + (y + 0.5) * cell - pz;
                        if (dx * dx + dz * dz > radius * radius) continue;
                        int i = y * n + x;
                        if (amounts[i] < amount) amounts[i] = amount;
                    }
            }
            return amounts;
        }

        private static void ReportDeposits(List<ReportEntry> report, List<string> notes, string name, ushort[] cells, List<MineralRecord> records,
            double cellKm2, double radius, string remark, string none)
        {
            int count = NaturalResourcesPlan.CellsWith(cells);
            if (records.Count == 0)
            {
                report.Add(new ReportEntry(Outcome.Skipped, name, none));
                return;
            }
            int mined = records.Count(r => r.WasMined);
            report.Add(new ReportEntry(Outcome.Approximated, name, Km2(count * cellKm2) + " in " + count.ToString("N0", CultureInfo.InvariantCulture)
                + " cells: a patch of " + radius.ToString("0", CultureInfo.InvariantCulture) + " m around each of " + records.Count + " USGS mineral record(s) ("
                + mined + " mined, full; " + (records.Count - mined) + " only found, half)" + remark, records.Count));
            notes.Add(name + " records: " + string.Join("; ", records.Take(12).Select(r => (r.Name.Length > 0 ? r.Name : "unnamed") + " (" + r.Status + ", " + string.Join(" ", r.Codes) + ")"))
                + (records.Count > 12 ? "; and " + (records.Count - 12) + " more" : string.Empty));
        }

        /// <summary>Per resource cell, the share of its ground cells that are farmland, as an amount; 0 where the cell's centre is water.</summary>
        private static ushort[] Fertility(GroundPlan ground, WaterPlan? water, int n, double size)
        {
            var farmland = new int[n * n];
            var all = new int[n * n];
            double half = size / 2, cell = size / n;
            for (int r = 0; r < ground.Resolution; r++)
                for (int c = 0; c < ground.Resolution; c++)
                {
                    (double x, double z) = ground.CellCentre(r, c);
                    int index = Index(x, z, half, cell, n);
                    if (index < 0) continue;
                    all[index]++;
                    GroundClass kind = ground.ClassAt(r, c);
                    if (GroundPaintTable.IsFarmland(kind)) farmland[index]++;
                }
            var amounts = new ushort[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int i = y * n + x;
                    if (all[i] == 0 || farmland[i] == 0) continue;
                    if (water != null && water.IsWaterAt(-half + (x + 0.5) * cell, -half + (y + 0.5) * cell)) continue;
                    amounts[i] = (ushort)Math.Round((double)NaturalResourcesPlan.MaximumAmount * farmland[i] / all[i]);
                }
            return amounts;
        }

        /// <summary>The amounts added up as full cells (amount / 10,000), as the game turns a resource total into an area.</summary>
        private static double FullCells(ushort[] cells)
        {
            long sum = 0;
            foreach (ushort v in cells) sum += v;
            return (double)sum / NaturalResourcesPlan.MaximumAmount;
        }

        /// <summary>The cell index of a point in CS2 metres from the map centre, or -1 off the grid.</summary>
        internal static int Index(double x, double z, double half, double cell, int n)
        {
            int cx = (int)Math.Floor((x + half) / cell), cy = (int)Math.Floor((z + half) / cell);
            if (cx < 0 || cy < 0 || cx >= n || cy >= n) return -1;
            return cy * n + cx;
        }

        internal static string Km2(double km2) => km2.ToString("0.00", CultureInfo.InvariantCulture) + " km²";

        private static string Cells(int cells, double cell) =>
            cells.ToString("N0", CultureInfo.InvariantCulture) + " cells of " + cell.ToString("0.#", CultureInfo.InvariantCulture) + " m";
    }
}
