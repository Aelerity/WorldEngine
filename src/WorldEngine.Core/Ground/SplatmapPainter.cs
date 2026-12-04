using System;
using System.Threading;
using System.Threading.Tasks;

namespace WorldEngine.Core.Ground
{
    /// <summary>
    /// Turns the class grid into the game's splatmap, texel by texel, so the paint looks like ground
    /// and not like cells:
    /// <list type="bullet">
    /// <item>Per slot, the cells' presence and strength are blurred with a tent a few metres wide
    /// (<see cref="GroundPaintTable.SoftEdgeCells"/>; sand keeps a narrow one, so beaches stay crisp)
    /// and sampled bilinearly per texel, so a coarse class grid or a polygon edge becomes a smooth
    /// blend instead of a step.</item>
    /// <item>The sample point is moved by a gentle, smooth wobble of about one cell
    /// (<see cref="GroundPaintTable.EdgeWobbleCells"/>), so straight cell runs and polygon corners
    /// become natural, irregular outlines, and by a slower sway of <see cref="GroundPaintTable.EdgeSwayCells"/>,
    /// so the long straight sides of simplified map polygons bend gently.</item>
    /// <item>The 16 steps the game keeps per slot are reached by ordered dither, as the game's own brush does,
    /// so gentle changes of strength do not band.</item>
    /// <item>Large uniform areas get a gentle low-frequency variation of strength
    /// (<see cref="GroundPaintTable.ToneVariation"/>), and each field its own strength.</item>
    /// </list>
    /// Every random-looking part is a hash of the place's seed and the position: the same request
    /// gives the same texels. Paint is zero on water (the water's edge stays sharp), fades on steep
    /// slopes, carries the field strips, and is packed as the game stores it (4 bits per slot).
    /// </summary>
    internal static class SplatmapPainter
    {
        private const int GroundPlanSlots = 4;

        /// <summary>The 4 x 4 ordered dither matrix.</summary>
        private static readonly int[] Bayer = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };

        /// <param name="classes">Class per cell, row 0 north.</param>
        /// <param name="fields">Field per cell, row 0 north.</param>
        /// <param name="fade">Per cell, 0 to 1: how much paint the slope allows.</param>
        /// <param name="isWater">Water at a point in CS2 metres, or null.</param>
        /// <param name="stripMetres">Strip spacing in CS2 metres.</param>
        /// <param name="seed">The place's seed, for the wobble and the tone variation.</param>
        public static byte[] Paint(byte[] classes, int n, GroundFields fields, float[]? fade, int texels, double mapSize,
            Func<double, double, bool>? isWater, double stripMetres, uint seed, CancellationToken token, TerrainSet set = TerrainSet.Temperate)
        {
            int kinds = Enum.GetValues(typeof(GroundClass)).Length;
            var slotOf = new int[kinds];
            var weightOf = new float[kinds];
            var strips = new bool[kinds];
            for (int k = 0; k < kinds; k++)
            {
                GroundPaint? paint = GroundPaintTable.For((GroundClass)k, set);
                if (paint == null) continue;
                slotOf[k] = paint.Slot;
                weightOf[k] = paint.Weight / 255f;
            }
            strips[(int)GroundClass.FarmlandPloughed] = strips[(int)GroundClass.FarmlandStubble] = true;

            // Per slot: presence (0/1) and strength (weight x the field's own strength) on the cell grid, then blurred.
            int cells = n * n;
            var presence = new float[GroundPlanSlots + 1][];
            var strength = new float[GroundPlanSlots + 1][];
            for (int s = 1; s <= GroundPlanSlots; s++) { presence[s] = new float[cells]; strength[s] = new float[cells]; }
            Parallel.For(0, n, new ParallelOptions { CancellationToken = token }, r =>
            {
                for (int i = r * n, end = i + n; i < end; i++)
                {
                    int k = classes[i], s = slotOf[k];
                    if (s == 0) continue;
                    presence[s][i] = 1;
                    int field = fields.Ids[i];
                    strength[s][i] = weightOf[k] * (field != 0 ? fields.Strength[field] : 1f);
                }
            });
            var lows = new double[GroundPlanSlots + 1];
            var highs = new double[GroundPlanSlots + 1];
            for (int s = 1; s <= GroundPlanSlots; s++)
            {
                bool sand = s == GroundPaintTable.SandSlot;
                double radius = sand ? GroundPaintTable.SharpEdgeCells : GroundPaintTable.SoftEdgeCells;
                lows[s] = sand ? 0.3 : 0.2;
                highs[s] = sand ? 0.7 : 0.8;
                presence[s] = Blur(presence[s], n, radius, token);
                strength[s] = Blur(strength[s], n, radius, token);
            }
            // Bare rock keeps a crisp edge, as outcrops have: paint of the ground around it stops there.
            var bare = new float[cells];
            for (int i = 0; i < cells; i++) if (classes[i] == (byte)GroundClass.Bare) bare[i] = 1;
            bare = Blur(bare, n, GroundPaintTable.SharpEdgeCells, token);

            var packed = new byte[checked(2 * texels * texels)];
            double ratio = (double)n / texels, texel = mapSize / texels, half = mapSize / 2;
            double depth = GroundPaintTable.FieldStripDepth, wobble = GroundPaintTable.EdgeWobbleCells;
            double wobbleWave = GroundPaintTable.EdgeWobbleWavelengthCells, variation = GroundPaintTable.ToneVariation;
            double sway = GroundPaintTable.EdgeSwayCells, swayWave = GroundPaintTable.EdgeSwayWavelengthCells;
            uint seedSwayU = Mix(seed ^ 0x3C6EF372u), seedSwayV = Mix(seed ^ 0xA54FF53Au);
            double broad = GroundPaintTable.ToneBroadMetres * n / mapSize, fine = GroundPaintTable.ToneFineMetres * n / mapSize; // in cells
            uint seedU = Mix(seed ^ 0x68E31DA4u), seedV = Mix(seed ^ 0xB5297A4Du), seedBroad = Mix(seed ^ 0x1B56C4E9u), seedFine = Mix(seed ^ 0x7F4A7C15u);
            Parallel.For(0, texels, new ParallelOptions { CancellationToken = token }, ty =>
            {
                double z = -half + (ty + 0.5) * texel;
                double v0 = (texels - 1 - ty + 0.5) * ratio - 0.5; // row (north first) in cell units, cell centres at integers
                for (int tx = 0; tx < texels; tx++)
                {
                    double u0 = (tx + 0.5) * ratio - 0.5;
                    double u = u0 + wobble * (2 * Noise(u0 / wobbleWave, v0 / wobbleWave, seedU) - 1) + sway * (2 * Noise(u0 / swayWave, v0 / swayWave, seedSwayU) - 1);
                    double v = v0 + wobble * (2 * Noise(u0 / wobbleWave, v0 / wobbleWave, seedV) - 1) + sway * (2 * Noise(u0 / swayWave, v0 / swayWave, seedSwayV) - 1);
                    double keep = (fade == null ? 1 : Bilinear(fade, n, u0, v0)) * (1 - SmoothStep(0.3, 0.7, Bilinear(bare, n, u0, v0)));
                    if (keep <= 0) continue;
                    int red = 0, green = 0;
                    double dither = (Bayer[(ty & 3) * 4 + (tx & 3)] + 0.5) / 16;
                    bool water = false, waterKnown = false;
                    double tone = -1, strip = -1;
                    for (int s = 1; s <= GroundPlanSlots; s++)
                    {
                        double cover = Bilinear(presence[s], n, u, v);
                        if (cover <= lows[s]) continue;
                        if (!waterKnown) { waterKnown = true; water = isWater != null && isWater(-half + (tx + 0.5) * texel, z); }
                        if (water) break;
                        double mean = Bilinear(strength[s], n, u, v) / cover;
                        if (tone < 0)
                            tone = 1 - variation * (0.5 * Noise(u0 / broad, v0 / broad, seedBroad) + 0.5 * Noise(u0 / fine, v0 / fine, seedFine));
                        double level = mean * SmoothStep(lows[s], highs[s], cover) * keep * (s == GroundPaintTable.SandSlot ? 1 : tone);
                        if (s == GroundPaintTable.DirtSlot || s == GroundPaintTable.DryGrassSlot)
                        {
                            if (strip < 0) strip = Strip(classes, n, fields, strips, u0, v0, -half + (tx + 0.5) * texel, z, depth, stripMetres);
                            level *= strip;
                        }
                        // Ordered dither to the game's 16 steps (as its own brush does), so gentle changes stay gentle instead of banding.
                        int nibble = (int)Math.Floor(level * 15 + dither);
                        if (nibble <= 0) continue;
                        if (nibble > 15) nibble = 15;
                        if (s == 1) red |= nibble; else if (s == 2) red |= nibble << 4; else if (s == 3) green |= nibble; else green |= nibble << 4;
                    }
                    if (red == 0 && green == 0) continue;
                    int i = (ty * texels + tx) * 2;
                    packed[i] = (byte)red;
                    packed[i + 1] = (byte)green;
                }
            });
            return packed;
        }

        /// <summary>The faint strips of the field under a texel: 1 off fields, down to 1 - depth in a strip's trough.</summary>
        private static double Strip(byte[] classes, int n, GroundFields fields, bool[] strips, double u, double v, double x, double z, double depth, double stripMetres)
        {
            int nr = Math.Min(n - 1, Math.Max(0, (int)Math.Round(v))), nc = Math.Min(n - 1, Math.Max(0, (int)Math.Round(u)));
            int nearest = nr * n + nc, field = fields.Ids[nearest];
            if (field == 0 || depth <= 0 || !strips[classes[nearest]] || stripMetres <= 0) return 1;
            double d = x * fields.NormalX[field] + z * fields.NormalZ[field];
            return 1 - depth * 0.5 * (1 + Math.Cos(2 * Math.PI * d / stripMetres));
        }

        /// <summary>Separable tent blur of half-width <paramref name="radius"/> cells; edges clamp.</summary>
        internal static float[] Blur(float[] grid, int n, double radius, CancellationToken token)
        {
            int reach = (int)Math.Ceiling(radius) - (Math.Ceiling(radius) == radius ? 1 : 0);
            if (reach < 1) return grid;
            var kernel = new float[2 * reach + 1];
            double sum = 0;
            for (int d = -reach; d <= reach; d++) sum += kernel[d + reach] = (float)Math.Max(0, 1 - Math.Abs(d) / radius);
            for (int d = 0; d < kernel.Length; d++) kernel[d] = (float)(kernel[d] / sum);
            var across = new float[grid.Length];
            Parallel.For(0, n, new ParallelOptions { CancellationToken = token }, r =>
            {
                int row = r * n;
                for (int c = 0; c < n; c++)
                {
                    float total = 0;
                    for (int d = -reach; d <= reach; d++)
                    {
                        int cc = c + d;
                        cc = cc < 0 ? 0 : cc >= n ? n - 1 : cc;
                        total += kernel[d + reach] * grid[row + cc];
                    }
                    across[row + c] = total;
                }
            });
            var result = new float[grid.Length];
            Parallel.For(0, n, new ParallelOptions { CancellationToken = token }, r =>
            {
                for (int c = 0; c < n; c++)
                {
                    float total = 0;
                    for (int d = -reach; d <= reach; d++)
                    {
                        int rr = r + d;
                        rr = rr < 0 ? 0 : rr >= n ? n - 1 : rr;
                        total += kernel[d + reach] * across[rr * n + c];
                    }
                    result[r * n + c] = total;
                }
            });
            return result;
        }

        /// <summary>Smooth value noise in 0..1 with one lattice point per unit: deterministic in the seed and position.</summary>
        internal static double Noise(double x, double y, uint seed)
        {
            double fx = Math.Floor(x), fy = Math.Floor(y);
            int ix = (int)fx, iy = (int)fy;
            double a = x - fx, b = y - fy;
            a = a * a * (3 - 2 * a);
            b = b * b * (3 - 2 * b);
            double h00 = Lattice(ix, iy, seed), h10 = Lattice(ix + 1, iy, seed), h01 = Lattice(ix, iy + 1, seed), h11 = Lattice(ix + 1, iy + 1, seed);
            double top = h00 + (h10 - h00) * a, bottom = h01 + (h11 - h01) * a;
            return top + (bottom - top) * b;
        }

        private static double Lattice(int x, int y, uint seed) => Mix(seed ^ Mix((uint)x ^ Mix((uint)y ^ 0x9E3779B9u))) / 4294967296d;

        private static uint Mix(uint x) => GroundFields.Mix(x);

        private static double SmoothStep(double edge0, double edge1, double x)
        {
            double t = (x - edge0) / (edge1 - edge0);
            t = t < 0 ? 0 : t > 1 ? 1 : t;
            return t * t * (3 - 2 * t);
        }

        private static double Bilinear(float[] grid, int n, double u, double v)
        {
            if (n < 2) return grid[0];
            u = Math.Max(0, Math.Min(n - 1, u));
            v = Math.Max(0, Math.Min(n - 1, v));
            int c = Math.Min((int)u, n - 2), r = Math.Min((int)v, n - 2);
            double a = u - c, b = v - r;
            int i = r * n + c;
            double top = grid[i] + (grid[i + 1] - grid[i]) * a;
            double bottom = grid[i + n] + (grid[i + n + 1] - grid[i + n]) * a;
            return top + (bottom - top) * b;
        }
    }
}
