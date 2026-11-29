using System;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The natural resources to write into the game's resource cells: one amount per cell for
    /// fertile land, ore, oil and groundwater, on the game's square grid over the playable area.
    /// Forest is not a cell in the game: it follows the planted trees, so only its tally is here.
    /// Amounts run from 0 to <see cref="MaximumAmount"/>, the game's full cell.
    /// </summary>
    public sealed class NaturalResourcesPlan
    {
        /// <summary>A full cell in the game (NaturalResourceSystem.MAX_BASE_RESOURCES, GroundWaterSystem.kMaxGroundWater).</summary>
        public const int MaximumAmount = 10000;

        public NaturalResourcesPlan(int resolution, double mapSizeMetres, ushort[]? fertility, ushort[]? ore, ushort[]? oil, ushort[]? groundWater,
            int forestTrees, int forestCells)
        {
            if (resolution < 1) throw new ArgumentOutOfRangeException(nameof(resolution));
            foreach (ushort[]? cells in new[] { fertility, ore, oil, groundWater })
                if (cells != null && (cells.Length != checked(resolution * resolution) || cells.Any(v => v > MaximumAmount)))
                    throw new ArgumentException("One amount of at most " + MaximumAmount + " per cell.");
            Resolution = resolution;
            MapSizeMetres = mapSizeMetres;
            CellMetres = mapSizeMetres / resolution;
            Fertility = fertility;
            Ore = ore;
            Oil = oil;
            GroundWater = groundWater;
            ForestTrees = forestTrees;
            ForestCells = forestCells;
        }

        /// <summary>Cells per side, as the game's resource map has them.</summary>
        public int Resolution { get; }

        /// <summary>Width of the playable area in CS2 metres.</summary>
        public double MapSizeMetres { get; }

        /// <summary>Width of one cell in CS2 metres.</summary>
        public double CellMetres { get; }

        // Cell arrays are in the game's order: index x + Resolution * y, x east from the west edge,
        // y north from the south edge. Null: the resource could not be planned and the game's own
        // cells are left as they are. The arrays are shared; do not change them.

        /// <summary>Fertile land per cell, or null.</summary>
        public ushort[]? Fertility { get; }

        /// <summary>Ore per cell, or null.</summary>
        public ushort[]? Ore { get; }

        /// <summary>Oil per cell, or null.</summary>
        public ushort[]? Oil { get; }

        /// <summary>Groundwater per cell (the game's amount and maximum), or null.</summary>
        public ushort[]? GroundWater { get; }

        /// <summary>Planted trees the game will count as forest.</summary>
        public int ForestTrees { get; }

        /// <summary>Cells holding at least one planted tree.</summary>
        public int ForestCells { get; }

        /// <summary>Centre of a cell in CS2 metres from the map centre (x east, z north); y counts from the south edge.</summary>
        public (double X, double Z) CellCentre(int x, int y) =>
            (-MapSizeMetres / 2 + (x + 0.5) * CellMetres, -MapSizeMetres / 2 + (y + 0.5) * CellMetres);

        /// <summary>Cells holding any of a resource; 0 for one not planned.</summary>
        public static int CellsWith(ushort[]? cells) => cells == null ? 0 : cells.Count(v => v > 0);
    }
}
