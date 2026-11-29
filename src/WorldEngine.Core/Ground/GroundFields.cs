using System;
using System.Collections.Generic;

namespace WorldEngine.Core.Ground
{
    /// <summary>
    /// Cuts cropland into fields along real boundaries only: mapped farmland outlines, the planned
    /// roads, paths and railways, and everything that is not cropland (tree lines, water, towns).
    /// Each connected piece is one field with one look (ploughed, stubble or green) picked by a
    /// stable hash of where it is, and its long axis for the strips. A piece too small to be a field,
    /// or too large to be one (no boundary data cut it), keeps the calm cropland look.
    /// </summary>
    internal sealed class GroundFields
    {
        private GroundFields(int[] ids, int count, double[] normalX, double[] normalZ, float[] strength)
        {
            Ids = ids; Count = count; NormalX = normalX; NormalZ = normalZ; Strength = strength;
        }

        /// <summary>Per field id, its own paint strength (<see cref="GroundPaintTable.WeakestField"/> to 1).</summary>
        public float[] Strength { get; }

        /// <summary>Field per cell (row 0 north), 0 where none.</summary>
        public int[] Ids { get; }

        /// <summary>Fields, ids 1 to Count.</summary>
        public int Count { get; }

        /// <summary>Per field id, the unit direction across its long axis (x east, z north): strips run along the long axis.</summary>
        public double[] NormalX { get; }

        public double[] NormalZ { get; }

        /// <summary>
        /// Splits the <see cref="GroundClass.Cropland"/> cells of <paramref name="classes"/> (row 0
        /// north) into fields and gives each its look, in place. <paramref name="cuts"/> marks cells a
        /// field boundary crosses.
        /// </summary>
        /// <param name="shares">Share of ploughed, stubble and green fields (<see cref="GroundPaintTable.FieldSharesFor"/>).</param>
        public static GroundFields Cut(byte[] classes, bool[] cuts, int n, double realCellMetres, uint seed, double[] shares)
        {
            var label = new int[classes.Length];
            const byte crop = (byte)GroundClass.Cropland;
            var queue = new int[classes.Length];
            var pieces = new List<double[]>(); // cells, sum c, sum r, sum cc, sum rr, sum cr
            pieces.Add(new double[6]);
            for (int start = 0; start < classes.Length; start++)
            {
                if (classes[start] != crop || cuts[start] || label[start] != 0) continue;
                int id = pieces.Count;
                var s = new double[6];
                pieces.Add(s);
                int head = 0, tail = 0;
                queue[tail++] = start;
                label[start] = id;
                while (head < tail)
                {
                    int i = queue[head++];
                    int r = i / n, c = i - r * n;
                    s[0]++; s[1] += c; s[2] += r; s[3] += (double)c * c; s[4] += (double)r * r; s[5] += (double)c * r;
                    if (c > 0) Visit(i - 1);
                    if (c < n - 1) Visit(i + 1);
                    if (r > 0) Visit(i - n);
                    if (r < n - 1) Visit(i + n);
                }

                void Visit(int j)
                {
                    if (classes[j] != crop || cuts[j] || label[j] != 0) return;
                    label[j] = id;
                    queue[tail++] = j;
                }
            }

            // The cut cells themselves belong to a field beside them, so a field's look reaches its edge.
            for (int pass = 0; pass < 2; pass++)
            {
                var grown = (int[])label.Clone();
                for (int i = 0; i < classes.Length; i++)
                {
                    if (classes[i] != crop || label[i] != 0) continue;
                    int r = i / n, c = i - r * n;
                    int next = c > 0 && label[i - 1] != 0 ? label[i - 1] : c < n - 1 && label[i + 1] != 0 ? label[i + 1]
                        : r > 0 && label[i - n] != 0 ? label[i - n] : r < n - 1 && label[i + n] != 0 ? label[i + n] : 0;
                    grown[i] = next;
                }
                label = grown;
            }

            // Real fields get ids and looks; pieces too small or too large stay calm cropland (id 0).
            double hectaresPerCell = realCellMetres * realCellMetres / 1e4;
            var ids = new int[pieces.Count];
            var looks = new byte[pieces.Count];
            var normalX = new List<double> { 0 };
            var normalZ = new List<double> { 0 };
            var strength = new List<float> { 1f };
            int count = 0;
            for (int p = 1; p < pieces.Count; p++)
            {
                double[] s = pieces[p];
                double hectares = s[0] * hectaresPerCell;
                if (hectares < GroundPaintTable.SmallestFieldHectares || hectares > GroundPaintTable.LargestFieldHectares) continue;
                ids[p] = ++count;
                double mc = s[1] / s[0], mr = s[2] / s[0];
                // Stable look and strength: from where the field's middle is, to the nearest 4 cells
                // (fine enough that neighbouring fields choose apart, coarse enough to survive a tiny shift).
                uint h = Mix(seed ^ Mix((uint)(int)Math.Round(mc / 4) ^ Mix((uint)(int)Math.Round(mr / 4) ^ 0x2545F491u)));
                double pick = h / 4294967296d;
                strength.Add((float)(GroundPaintTable.WeakestField + (1 - GroundPaintTable.WeakestField) * (Mix(h ^ 0x5bd1e995u) / 4294967296d)));
                looks[p] = (byte)(pick < shares[0] ? GroundClass.FarmlandPloughed : pick < shares[0] + shares[1] ? GroundClass.FarmlandStubble : GroundClass.FarmlandGreen);
                // Long axis from the second moments, in map axes (x east = column, z north = -row).
                double xx = s[3] / s[0] - mc * mc, zz = s[4] / s[0] - mr * mr, xz = -(s[5] / s[0] - mc * mr);
                double angle = 0.5 * Math.Atan2(2 * xz, xx - zz);
                normalX.Add(-Math.Sin(angle));
                normalZ.Add(Math.Cos(angle));
            }

            var fieldIds = new int[classes.Length];
            for (int i = 0; i < classes.Length; i++)
            {
                if (classes[i] != crop) continue;
                int p = label[i];
                if (p == 0 || ids[p] == 0) continue;
                fieldIds[i] = ids[p];
                classes[i] = looks[p];
            }
            return new GroundFields(fieldIds, count, normalX.ToArray(), normalZ.ToArray(), strength.ToArray());
        }

        internal static uint Mix(uint x)
        {
            x ^= x >> 16; x *= 0x7FEB352Du;
            x ^= x >> 15; x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }
    }
}
