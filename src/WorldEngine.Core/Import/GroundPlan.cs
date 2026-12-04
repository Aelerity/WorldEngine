using System;
using WorldEngine.Core.Ground;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The ground paint: one <see cref="GroundClass"/> and field per cell of a square class grid over
    /// the playable area, and from them the exact contents of the game's splatmap: four 4-bit
    /// weights per texel, packed as the game stores them, for the Mod to copy in as they are.
    /// </summary>
    public sealed class GroundPlan
    {
        /// <summary>The game's paint slots (Extra1 to Extra4).</summary>
        public const int Slots = 4;

        /// <summary>Texels per side of the game's splatmap over the playable area (TerrainMaterialSystem.UserSplatmap, CS2 1.6.4f1).</summary>
        public const int SplatmapTexels = 4096;

        private readonly byte[] _classes; // row 0 north
        private readonly int[] _fields;   // row 0 north, 0 = not a field
        private readonly int[] _counts;
        private readonly byte[] _packed;  // rows south first, two bytes per texel
        private readonly long[] _paintedTexels = new long[Slots + 1];

        /// <summary>The game's set of terrain textures the paint was planned for; the Mod switches the map to it before painting.</summary>
        public Ground.TerrainSet TerrainSet { get; internal set; }

        internal GroundPlan(int resolution, double mapSizeMetres, byte[] classes, int[] fields, int fieldCount, int texels, byte[] packedTexels, int steepCells)
        {
            if (resolution < 1) throw new ArgumentOutOfRangeException(nameof(resolution));
            if (classes == null || classes.Length != checked(resolution * resolution)) throw new ArgumentException("One class per cell.", nameof(classes));
            if (fields == null || fields.Length != classes.Length) throw new ArgumentException("One field per cell.", nameof(fields));
            if (packedTexels == null || packedTexels.Length != checked(2 * texels * texels)) throw new ArgumentException("Two bytes per texel.", nameof(packedTexels));
            Resolution = resolution;
            MapSizeMetres = mapSizeMetres;
            CellMetres = mapSizeMetres / resolution;
            Texels = texels;
            TexelMetres = mapSizeMetres / texels;
            _classes = classes;
            _fields = fields;
            FieldCount = fieldCount;
            SteepCells = steepCells;
            _packed = packedTexels;
            _counts = new int[Enum.GetValues(typeof(GroundClass)).Length];
            foreach (byte c in classes) _counts[c]++;
            for (int i = 0; i < packedTexels.Length; i += 2)
            {
                byte red = packedTexels[i], green = packedTexels[i + 1];
                if (red == 0 && green == 0) continue;
                PaintedTexels++;
                if ((red & 15) != 0) _paintedTexels[1]++;
                if ((red >> 4) != 0) _paintedTexels[2]++;
                if ((green & 15) != 0) _paintedTexels[3]++;
                if ((green >> 4) != 0) _paintedTexels[4]++;
            }
        }

        /// <summary>Cells per side of the class grid.</summary>
        public int Resolution { get; }

        /// <summary>Width of the playable area in CS2 metres.</summary>
        public double MapSizeMetres { get; }

        /// <summary>Width of one class cell in CS2 metres.</summary>
        public double CellMetres { get; }

        /// <summary>Texels per side of the paint (the game's splatmap).</summary>
        public int Texels { get; }

        /// <summary>Width of one texel in CS2 metres.</summary>
        public double TexelMetres { get; }

        /// <summary>Fields the cropland was cut into (ids 1 to FieldCount).</summary>
        public int FieldCount { get; }

        /// <summary>Cells of a painted class too steep to hold paint: left to the game's own rock.</summary>
        public int SteepCells { get; }

        /// <summary>Texels with any paint.</summary>
        public long PaintedTexels { get; }

        /// <summary>Texels holding paint of one slot.</summary>
        public long PaintedTexelsOf(int slot) => _paintedTexels[CheckSlot(slot)];

        /// <summary>
        /// The splatmap as the game stores it: two bytes per texel, R = slot 1 | slot 2 &lt;&lt; 4,
        /// G = slot 3 | slot 4 &lt;&lt; 4; the first row is the south edge, column 0 the west edge.
        /// The array is shared; do not change it.
        /// </summary>
        public byte[] PackedTexels => _packed;

        /// <summary>The weight (0 to 15) of a slot at a texel; row 0 is the south edge.</summary>
        public int TexelWeight(int slot, int rowFromSouth, int column)
        {
            CheckSlot(slot);
            int i = (rowFromSouth * Texels + column) * 2;
            return slot == 1 ? _packed[i] & 15 : slot == 2 ? _packed[i] >> 4 : slot == 3 ? _packed[i + 1] & 15 : _packed[i + 1] >> 4;
        }

        /// <summary>The weight (0 to 15) of a slot at a point in CS2 metres from the map centre; 0 off the map.</summary>
        public int TexelWeightAtPoint(int slot, double x, double z)
        {
            double half = MapSizeMetres / 2;
            if (x < -half || x > half || z < -half || z > half) return 0;
            int column = Math.Min(Texels - 1, (int)Math.Floor((x + half) / TexelMetres));
            int row = Math.Min(Texels - 1, (int)Math.Floor((z + half) / TexelMetres));
            return TexelWeight(slot, row, column);
        }

        /// <summary>The class of a cell; row 0 is the north edge, column 0 the west edge.</summary>
        public GroundClass ClassAt(int row, int column) => (GroundClass)_classes[row * Resolution + column];

        /// <summary>The field of a cell (1 to <see cref="FieldCount"/>), or 0 where it is no field.</summary>
        public int FieldAt(int row, int column) => _fields[row * Resolution + column];

        /// <summary>The class at a point in CS2 metres from the map centre (x east, z north); None off the map.</summary>
        public GroundClass ClassAtPoint(double x, double z)
        {
            double half = MapSizeMetres / 2;
            if (x < -half || x > half || z < -half || z > half) return GroundClass.None;
            int column = Math.Min(Resolution - 1, (int)Math.Floor((x + half) / CellMetres));
            int row = Math.Min(Resolution - 1, (int)Math.Floor((half - z) / CellMetres));
            return ClassAt(row, column);
        }

        /// <summary>Centre of a cell in CS2 metres from the map centre.</summary>
        public (double X, double Z) CellCentre(int row, int column) =>
            (-MapSizeMetres / 2 + (column + 0.5) * CellMetres, MapSizeMetres / 2 - (row + 0.5) * CellMetres);

        /// <summary>Cells of a class.</summary>
        public int CellCount(GroundClass kind) => _counts[(int)kind];

        private static int CheckSlot(int slot)
        {
            if (slot < 1 || slot > Slots) throw new ArgumentOutOfRangeException(nameof(slot));
            return slot;
        }
    }
}
