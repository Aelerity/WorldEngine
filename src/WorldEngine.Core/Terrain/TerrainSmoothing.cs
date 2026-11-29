using System;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Terrain
{
    /// <summary>
    /// Tames noisy elevation data. Flat ground is blurred strongly; hills, which stand well apart
    /// from their blurred version, keep their shape. Ground that is exactly flat stays exactly flat.
    /// Adapted from Real World Maps: Overlay &amp; Builder (cs2-map-overlay, MIT), TerrainSmoothing.cs.
    /// </summary>
    public static class TerrainSmoothing
    {
        // Per level (light, strong): CS2 metres of blur on flat ground; how far (metres) ground must
        // stand from its blurred version to start and to finish keeping its detail; and a blur
        // everywhere, in source pixels.
        private static readonly double[] FlatMetres = { 60d, 220d };
        private static readonly float[] DetailFrom = { 2f, 5f };
        private static readonly float[] DetailTo = { 8f, 30f };
        private static readonly double[] SourcePixels = { 0.5d, 1.5d };

        /// <summary>Returns the smoothed grid; <paramref name="grid"/> itself is not changed.</summary>
        /// <param name="sourceSpacingMetres">Size of one source-data pixel in CS2 metres.</param>
        public static TerrainGrid Apply(TerrainGrid grid, Smoothing level, double sourceSpacingMetres)
        {
            if (grid == null) throw new ArgumentNullException(nameof(grid));
            if (level == Smoothing.Off) return grid;
            if (grid.Width != grid.Height) throw new ArgumentException("Smoothing needs a square grid.", nameof(grid));
            int i = level == Smoothing.Light ? 0 : 1;
            int size = grid.Width;
            double spacing = grid.GridSpacingMeters;
            float[] heights = grid.CloneValues();

            int everywhere = double.IsNaN(sourceSpacingMetres) || sourceSpacingMetres <= 0 ? 0 : (int)Math.Round(sourceSpacingMetres / spacing * SourcePixels[i]);
            if (everywhere > 0) BoxBlur(heights, size, everywhere, 2);

            int wide = Math.Max(1, (int)Math.Round(FlatMetres[i] / spacing));
            float[] flat = (float[])heights.Clone();
            BoxBlur(flat, size, wide, 2);
            float[] detail = new float[heights.Length];
            Parallel.For(0, heights.Length, k => detail[k] = Math.Abs(heights[k] - flat[k]));
            BoxBlur(detail, size, Math.Max(1, wide / 2), 1);

            float from = DetailFrom[i], span = DetailTo[i] - from;
            Parallel.For(0, heights.Length, k =>
            {
                float t = (detail[k] - from) / span;
                t = t < 0f ? 0f : t > 1f ? 1f : t;
                heights[k] = flat[k] + (heights[k] - flat[k]) * (t * t * (3f - 2f * t));
            });
            return new TerrainGrid(size, size, spacing, heights);
        }

        /// <summary>Separable running-sum box blur; two passes look close to a Gaussian.</summary>
        internal static void BoxBlur(float[] data, int size, int radius, int passes)
        {
            for (int pass = 0; pass < passes; pass++)
            {
                Parallel.For(0, size, () => new float[size], (row, _, line) => { BlurLine(data, row * size, 1, size, radius, line); return line; }, _ => { });
                Parallel.For(0, size, () => new float[size], (column, _, line) => { BlurLine(data, column, size, size, radius, line); return line; }, _ => { });
            }
        }

        private static void BlurLine(float[] data, int start, int step, int count, int radius, float[] line)
        {
            for (int i = 0; i < count; i++) line[i] = data[start + i * step];
            // Summed and divided in double so that a run of equal heights comes back exactly equal.
            double sum = 0d;
            int width = 2 * radius + 1;
            for (int i = -radius; i <= radius; i++) sum += line[Math.Max(0, Math.Min(count - 1, i))];
            for (int i = 0; i < count; i++)
            {
                data[start + i * step] = (float)(sum / width);
                sum += line[Math.Min(count - 1, i + radius + 1)] - line[Math.Max(0, i - radius)];
            }
        }
    }
}
