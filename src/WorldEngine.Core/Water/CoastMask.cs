using System;

namespace WorldEngine.Core.Water
{
    /// <summary>
    /// A square yes/no mask over the playable area, one bit per pixel, row 0 north. Holds the
    /// water polygons and the sea finer than the 7 m water map, so the coast follows the mapped
    /// shore instead of the water map's cell edges.
    /// </summary>
    public sealed class CoastMask
    {
        private readonly ulong[] _bits;
        private readonly int _words;

        public CoastMask(int resolution)
        {
            if (resolution < 1) throw new ArgumentOutOfRangeException(nameof(resolution));
            Resolution = resolution;
            _words = (resolution + 63) >> 6;
            _bits = new ulong[checked(_words * resolution)];
        }

        /// <summary>Pixels per side.</summary>
        public int Resolution { get; }

        public bool this[int row, int column] => ((_bits[row * _words + (column >> 6)] >> (column & 63)) & 1UL) != 0;

        /// <summary>True when any pixel of the row's 64-pixel word holding <paramref name="column"/> is set: a quick skip for empty stretches.</summary>
        internal bool AnyInWord(int row, int column) => _bits[row * _words + (column >> 6)] != 0;

        public void Set(int row, int column) => _bits[row * _words + (column >> 6)] |= 1UL << (column & 63);

        internal void Clear(int row, int column) => _bits[row * _words + (column >> 6)] &= ~(1UL << (column & 63));

        /// <summary>Sets the pixels <paramref name="first"/> to <paramref name="last"/> of a row (both included).</summary>
        public void SetSpan(int row, int first, int last)
        {
            if (first < 0) first = 0;
            if (last > Resolution - 1) last = Resolution - 1;
            if (first > last) return;
            int at = row * _words;
            int w0 = first >> 6, w1 = last >> 6;
            ulong low = ulong.MaxValue << (first & 63), high = ulong.MaxValue >> (63 - (last & 63));
            if (w0 == w1) { _bits[at + w0] |= low & high; return; }
            _bits[at + w0] |= low;
            for (int w = w0 + 1; w < w1; w++) _bits[at + w] = ulong.MaxValue;
            _bits[at + w1] |= high;
        }

        /// <summary>A mask that repeats each cell of <paramref name="cells"/> (n x n, row 0 north) over factor x factor pixels.</summary>
        public static CoastMask FromCells(bool[] cells, int n, int factor)
        {
            if (cells == null || cells.Length != checked(n * n)) throw new ArgumentException("cells");
            var mask = new CoastMask(checked(n * factor));
            for (int r = 0; r < n; r++)
                for (int c = 0; c < n; c++)
                {
                    if (!cells[r * n + c]) continue;
                    for (int k = 0; k < factor; k++) mask.SetSpan(r * factor + k, c * factor, c * factor + factor - 1);
                }
            return mask;
        }

        /// <summary>
        /// The pixel at a point in CS2 metres from the map centre (x east, z north) over a square of
        /// <paramref name="mapSizeMetres"/>; points on the east and south edges belong to the last
        /// pixels. False outside the square.
        /// </summary>
        public bool At(double x, double z, double mapSizeMetres)
        {
            double half = mapSizeMetres / 2d, pixel = mapSizeMetres / Resolution;
            if (!(x >= -half && x <= half && z >= -half && z <= half)) return false;
            int column = Math.Min(Resolution - 1, (int)Math.Floor((x + half) / pixel));
            int row = Math.Min(Resolution - 1, (int)Math.Floor((half - z) / pixel));
            return this[row, column];
        }
    }
}
