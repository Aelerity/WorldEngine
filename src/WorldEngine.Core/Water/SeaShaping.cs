using System;
using System.Threading.Tasks;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Water
{
    /// <summary>
    /// Shapes the land around the sea. Elevation data is flat near 0 m over the sea, which would
    /// leave only a film of water, so the sea gets a floor that deepens away from the shore; land
    /// on a coast that the data puts at or below sea level is lifted just above it, so the game's
    /// sea does not flood it; and low rivers that open into the sea become part of it instead of
    /// being held back by a dam of lifted land. Approach and depths after Real World Maps: Overlay
    /// &amp; Builder (MapOverlay/Lakes.cs, MIT).
    /// </summary>
    public static class SeaShaping
    {
        /// <summary>River areas lower than this (real metres) that touch the sea join it: the data over city rivers often reads a few metres high.</summary>
        public const float RiverMouthMaximumHeightMetres = 14f;

        /// <summary>Sea depth at the shoreline, in metres.</summary>
        public const float ShoreDepthMetres = 2f;

        /// <summary>Depth gained per metre away from the shore.</summary>
        public const float FloorSlope = 0.05f;

        public const float MaximumDepthMetres = 25f;

        /// <summary>Coastal land below this height is squeezed into 1 to 2 m above sea level.</summary>
        public const float LowLandMetres = 2f;

        /// <summary>
        /// The sea cells: every ocean cell, plus river cells (rivers and docks) joined to the ocean
        /// through river cells whose ground is below <see cref="RiverMouthMaximumHeightMetres"/>.
        /// <paramref name="groundHeight"/> gives a cell's real height; when it is null no river joins.
        /// </summary>
        public static bool[] MarkSea(WaterClass[] classes, int resolution, Func<int, float>? groundHeight)
        {
            if (classes == null || classes.Length != checked(resolution * resolution)) throw new ArgumentException("classes");
            int n = resolution;
            var sea = new bool[classes.Length];
            var queue = new int[classes.Length];
            int head = 0, tail = 0;
            for (int i = 0; i < classes.Length; i++)
                if (classes[i] == WaterClass.Ocean)
                {
                    sea[i] = true;
                    queue[tail++] = i;
                }
            if (groundHeight == null) return sea;
            while (head < tail)
            {
                int c = queue[head++];
                int r = c / n, k = c % n;
                if (k > 0) Visit(c - 1);
                if (k < n - 1) Visit(c + 1);
                if (r > 0) Visit(c - n);
                if (r < n - 1) Visit(c + n);
            }
            return sea;

            void Visit(int v)
            {
                if (sea[v] || classes[v] != WaterClass.River) return;
                float h = groundHeight(v);
                if (!(h < RiverMouthMaximumHeightMetres)) return;
                sea[v] = true;
                queue[tail++] = v;
            }
        }

        /// <summary>
        /// The terrain with the sea floor carved under every sea sample and coastal land lifted above
        /// sea level. Heights are real metres; the sea mask is <paramref name="resolution"/> cells
        /// per side over the same square as the grid, row 0 north.
        /// </summary>
        public static TerrainGrid Carve(TerrainGrid grid, bool[] sea, int resolution, CoastMask? fineSea = null)
        {
            if (grid == null) throw new ArgumentNullException(nameof(grid));
            if (sea == null || sea.Length != checked(resolution * resolution)) throw new ArgumentException("sea");
            int n = resolution;
            CoastMask fine = fineSea ?? CoastMask.FromCells(sea, n, 1);
            if (fine.Resolution % n != 0) throw new ArgumentException("The fine sea must be a whole multiple of the sea mask.", nameof(fineSea));
            int factor = fine.Resolution / n;
            double cellMetres = grid.GridSpacingMeters * (grid.Width - 1) / n, pixelMetres = cellMetres / factor;
            float[] shoreDistance = DistanceToLand(sea, n);
            bool[] nearShore = NearShore(fine, n, factor);
            var values = new float[checked(grid.Width * grid.Height)];
            // A sample at (row, column) lies row * spacing south of the north edge.
            double cellsPerSample = grid.GridSpacingMeters / cellMetres, pixelsPerSample = grid.GridSpacingMeters / pixelMetres;
            int last = fine.Resolution - 1;
            Parallel.For(0, grid.Height, row =>
            {
                int cellRow = Math.Min(n - 1, (int)Math.Floor(row * cellsPerSample));
                double v = row * pixelsPerSample;
                int pixelRow = Math.Min(last, (int)Math.Floor(v));
                for (int column = 0; column < grid.Width; column++)
                {
                    int cell = cellRow * n + Math.Min(n - 1, (int)Math.Floor(column * cellsPerSample));
                    double u = column * pixelsPerSample;
                    bool isSea = fine[pixelRow, Math.Min(last, (int)Math.Floor(u))];
                    // Metres to the mapped shore; only the band next to it needs the exact distance.
                    float shore = nearShore[cell] ? (float)(DistanceToOther(fine, u, v, isSea) * pixelMetres) : float.MaxValue;
                    if (float.IsInfinity(shore)) shore = float.MaxValue;
                    float h = grid[row, column];
                    if (isSea)
                    {
                        float depth = (float)Math.Min(MaximumDepthMetres, ShoreDepthMetres + shoreDistance[cell] * cellMetres * FloorSlope);
                        depth = Math.Min(depth, WaterlineDepthMetres + shore * ShoreRamp);
                        h = Math.Min(h, -depth);
                    }
                    else if (h < LowLandMetres)
                    {
                        // The data dips below zero over reclaimed land and fills: that is still dry land.
                        h = 1f + Math.Max(0f, h) / 2f;
                        h = Math.Min(h, WaterlineHeightMetres + shore * ShoreRamp);
                    }
                    else if (shore < float.MaxValue)
                    {
                        // Higher land right at the shore leans back a little (by at most a few metres:
                        // cliffs keep their height), so the sea-level line is not pulled out to the
                        // first sea sample under a bank.
                        h = Math.Min(h, Math.Max(WaterlineHeightMetres + shore * CliffRamp, h - CliffLowering));
                    }
                    values[row * grid.Width + column] = h;
                }
            });
            return new TerrainGrid(grid.Width, grid.Height, grid.GridSpacingMeters, values);
        }

        /// <summary>Sea depth right at the mapped shoreline: the sea floor starts here and deepens <see cref="ShoreRamp"/> per metre.</summary>
        public const float WaterlineDepthMetres = 1f;

        /// <summary>Height of lifted low land right at the shoreline, rising <see cref="ShoreRamp"/> per metre inland.</summary>
        public const float WaterlineHeightMetres = 0.5f;

        /// <summary>
        /// Metres of height per metre from the shoreline on both sides. Heights in proportion to the
        /// distance from the mapped shore put the game's sea-level line (it interpolates between the
        /// 3.5 m height samples) on the mapped shore instead of on a sample or cell edge.
        /// </summary>
        public const float ShoreRamp = 1f;

        /// <summary>Steepest rise, metres per metre, of land over the first metres from the shoreline (only within <see cref="ShoreSearch"/>).</summary>
        public const float CliffRamp = 4f;

        /// <summary>The most land at the shore is lowered by <see cref="CliffRamp"/>, in metres.</summary>
        public const float CliffLowering = 1.5f;

        /// <summary>How far, in fine pixels, the shoreline is looked for around a sample.</summary>
        private const int ShoreSearch = 3;

        /// <summary>
        /// The sea at the fine mask's resolution: the mapped water polygons in sea cells, and in dry
        /// cells next to the sea (the polygon reaches into a cell whose centre it misses). Lakes and
        /// rivers of inland cells stay out. Sea cells where no polygon pixel lies become land.
        /// </summary>
        public static CoastMask FineSea(bool[] sea, WaterClass[] classes, int n, CoastMask water)
        {
            if (sea == null || sea.Length != checked(n * n)) throw new ArgumentException("sea");
            if (classes == null || classes.Length != sea.Length) throw new ArgumentException("classes");
            if (water == null || water.Resolution % n != 0) throw new ArgumentException("water");
            int factor = water.Resolution / n, size = water.Resolution;
            var fine = new CoastMask(size);
            // Rows of the same 64-pixel words are written by one thread at a time: whole rows per thread.
            Parallel.For(0, size, r =>
            {
                int cellRow = r / factor;
                for (int c = 0; c < size; c++)
                {
                    if (!water.AnyInWord(r, c)) { c |= 63; continue; }
                    if (!water[r, c]) continue;
                    int cell = cellRow * n + c / factor;
                    if (sea[cell] || (classes[cell] == WaterClass.None && NextToSea(sea, n, cell))) fine.Set(r, c);
                }
            });
            return fine;
        }

        private static bool NextToSea(bool[] sea, int n, int cell)
        {
            int r = cell / n, c = cell % n;
            for (int dr = -1; dr <= 1; dr++)
                for (int dc = -1; dc <= 1; dc++)
                {
                    int rr = r + dr, cc = c + dc;
                    if (rr >= 0 && rr < n && cc >= 0 && cc < n && sea[rr * n + cc]) return true;
                }
            return false;
        }

        /// <summary>Cells within reach of a fine shoreline: a mixed cell, or unlike cells, within the search distance.</summary>
        private static bool[] NearShore(CoastMask fine, int n, int factor)
        {
            // 0 all land, 1 all sea, 2 mixed.
            var state = new byte[n * n];
            Parallel.For(0, n, r =>
            {
                for (int c = 0; c < n; c++)
                {
                    int count = 0;
                    for (int y = r * factor; y < (r + 1) * factor; y++)
                        for (int x = c * factor; x < (c + 1) * factor; x++)
                            if (fine[y, x]) count++;
                    state[r * n + c] = (byte)(count == 0 ? 0 : count == factor * factor ? 1 : 2);
                }
            });
            int reach = (ShoreSearch + factor - 1) / factor;
            var near = new bool[n * n];
            Parallel.For(0, n, r =>
            {
                for (int c = 0; c < n; c++)
                {
                    bool land = false, water = false, mixed = false;
                    for (int rr = Math.Max(0, r - reach); rr <= Math.Min(n - 1, r + reach) && !mixed; rr++)
                        for (int cc = Math.Max(0, c - reach); cc <= Math.Min(n - 1, c + reach); cc++)
                        {
                            byte s = state[rr * n + cc];
                            if (s == 2) { mixed = true; break; }
                            if (s == 0) land = true; else water = true;
                        }
                    near[r * n + c] = mixed || (land && water);
                }
            });
            return near;
        }

        /// <summary>Distance in pixels from the point (u, v), in pixel units, to the nearest pixel unlike <paramref name="isSea"/>; infinity when none lies within the search distance.</summary>
        private static double DistanceToOther(CoastMask fine, double u, double v, bool isSea)
        {
            int size = fine.Resolution;
            int pu = Math.Min(size - 1, (int)Math.Floor(u)), pv = Math.Min(size - 1, (int)Math.Floor(v));
            double best = double.PositiveInfinity;
            for (int y = Math.Max(0, pv - ShoreSearch); y <= Math.Min(size - 1, pv + ShoreSearch); y++)
                for (int x = Math.Max(0, pu - ShoreSearch); x <= Math.Min(size - 1, pu + ShoreSearch); x++)
                {
                    if (fine[y, x] == isSea) continue;
                    double ex = Math.Max(0d, Math.Max(x - u, u - (x + 1))), ey = Math.Max(0d, Math.Max(y - v, v - (y + 1)));
                    double d = Math.Sqrt(ex * ex + ey * ey);
                    if (d < best) best = d;
                }
            return best <= ShoreSearch ? best : double.PositiveInfinity;
        }

        /// <summary>Chamfer distance, in cells, from each cell to the nearest land cell; 0 on land.</summary>
        private static float[] DistanceToLand(bool[] sea, int n)
        {
            const float diagonal = 1.41421356f;
            var d = new float[sea.Length];
            for (int i = 0; i < d.Length; i++) d[i] = sea[i] ? float.MaxValue : 0f;
            for (int r = 0; r < n; r++)
                for (int c = 0; c < n; c++)
                {
                    int i = r * n + c;
                    if (c > 0) Relax(i, i - 1, 1f);
                    if (r > 0)
                    {
                        Relax(i, i - n, 1f);
                        if (c > 0) Relax(i, i - n - 1, diagonal);
                        if (c < n - 1) Relax(i, i - n + 1, diagonal);
                    }
                }
            for (int r = n - 1; r >= 0; r--)
                for (int c = n - 1; c >= 0; c--)
                {
                    int i = r * n + c;
                    if (c < n - 1) Relax(i, i + 1, 1f);
                    if (r < n - 1)
                    {
                        Relax(i, i + n, 1f);
                        if (c < n - 1) Relax(i, i + n + 1, diagonal);
                        if (c > 0) Relax(i, i + n - 1, diagonal);
                    }
                }
            return d;

            void Relax(int i, int j, float w)
            {
                if (d[j] == float.MaxValue) return;
                float v = d[j] + w;
                if (v < d[i]) d[i] = v;
            }
        }
    }
}
