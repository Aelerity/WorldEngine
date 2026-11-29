using System;

namespace WorldEngine.Core.Terrain
{
    /// <summary>
    /// The height range the game's terrain accepts, verified against the installed game
    /// (CS2 1.6.4f1, Game.dll, read with ilspycmd on 2026-11-11):
    /// <list type="bullet">
    /// <item>Default: <c>Game.Simulation.TerrainSystem.kDefaultHeightScaleOffset = new float2(4096f, 0f)</c>.</item>
    /// <item>Maximum: the Map Editor's Terrain panel height-scale field,
    /// <c>Game.UI.Editor.TerrainPanelSystem</c> (<c>min = 200.0, max = 10000.0</c>).
    /// <c>TerrainSystem.SetTerrainProperties</c> itself does not clamp; we stay inside what the
    /// editor lets a player set.</item>
    /// <item>A terrain sample's world height is <c>heightScaleOffset.y + raw / 65535 * heightScaleOffset.x</c>
    /// (<c>TerrainSystem.positionOffset.y == heightScaleOffset.y</c>), and <c>WaterSystem.SeaLevel</c>
    /// is an absolute world height (default 511.7 m), so a plan offset relative to sea level plus
    /// the map's sea level is the game offset.</item>
    /// <item>The game offset must stay 0. Vanilla maps keep it at 0 (the editor's Terrain panel
    /// changes only the scale), and the water simulation mixes frames when it is not: the water
    /// sources pass <c>m_Position - TerrainSystem.positionOffset</c> to the GPU (WaterSimulation.SourceJob),
    /// the sea kernels get <c>(scale, positionOffset.x, positionOffset.y)</c> where the others get
    /// <c>(scale, offset)</c>. With offset 531.7 m (game 1.6.4f1, Davis) the lakes stayed dry on
    /// screen while the game's water readback held 7 to 476 m of depth.</item>
    /// </list>
    /// </summary>
    public static class GameHeightRange
    {
        public const double DefaultScaleMetres = 4096d;
        public const double MaximumScaleMetres = 10000d;

        /// <summary><c>Game.Simulation.WaterSystem.kDefaultSeaLevel</c>, the sea level of a new map.</summary>
        public const double DefaultSeaLevelMetres = 511.7d;
    }

    /// <summary>
    /// The vertical fit of real heights into the game: where real heights sit relative to the
    /// game's sea level, the height range (scale) and the raw-zero height (offset, always game
    /// height 0, so minus the sea level), and the proportional squash factor when the land is
    /// taller than the largest range leaves room for above the sea level. Nothing above game
    /// height 0 is clipped. Approach after Real World Maps: Overlay &amp; Builder (MIT), which also
    /// keeps the game offset and fits the heights to the sea level, but squashing instead of
    /// clipping above the maximum.
    /// </summary>
    public sealed class HeightFit
    {
        /// <summary>How far above sea level the lowest land of an inland place sits.</summary>
        public const double InlandMarginMetres = 20d;

        private HeightFit(bool coastal, double lowest, double factor, double scale, double offset)
        {
            Coastal = coastal; _lowest = lowest; Factor = factor; HeightScaleMetres = scale; HeightOffsetMetres = offset;
        }

        private readonly double _lowest;

        /// <summary>True when real 0 m is placed at the game's sea level; false when the place is lifted inland.</summary>
        public bool Coastal { get; }

        /// <summary>Game metres per real metre vertically; 1 unless the relief had to be squashed.</summary>
        public double Factor { get; }

        public bool IsSquashed => Factor < 1d;

        /// <summary>Height in metres that the full 16-bit range spans.</summary>
        public double HeightScaleMetres { get; }

        /// <summary>Height relative to sea level of raw sample 0.</summary>
        public double HeightOffsetMetres { get; }

        /// <summary>
        /// Chooses the fit for real heights between <paramref name="lowestMetres"/> and
        /// <paramref name="highestMetres"/>.
        /// </summary>
        public static HeightFit Choose(double lowestMetres, double highestMetres, bool coastal, double seaLevelMetres = GameHeightRange.DefaultSeaLevelMetres)
        {
            if (double.IsNaN(lowestMetres) || double.IsInfinity(lowestMetres) || double.IsNaN(highestMetres) || double.IsInfinity(highestMetres) || highestMetres < lowestMetres)
                throw new ArgumentOutOfRangeException(nameof(highestMetres), "Heights must be finite with the highest not below the lowest.");
            // Coast: real 0 m stays at sea level, so the range spans the sea floor (or 0) to the summit.
            // Inland: the lowest land is the bottom of the range, lifted to the margin above sea level.
            if (double.IsNaN(seaLevelMetres) || seaLevelMetres < 0d || seaLevelMetres >= GameHeightRange.MaximumScaleMetres / 2d)
                throw new ArgumentOutOfRangeException(nameof(seaLevelMetres), seaLevelMetres, "The game's sea level must be between 0 and 5000 m.");
            // Raw sample 0 is game height 0 (the game's height offset stays 0, as on vanilla maps:
            // the water simulation does not work with any other), so the range holds the sea level
            // plus the land above it. A sea floor deeper than the sea level is cut at game height 0.
            double bottom = coastal ? 0d : lowestMetres;
            double margin = coastal ? 0d : InlandMarginMetres;
            double relief = Math.Max(0d, highestMetres - bottom);
            double room = GameHeightRange.MaximumScaleMetres - seaLevelMetres - margin;
            double factor = relief > room ? room / relief : 1d;
            double scale = Math.Min(GameHeightRange.MaximumScaleMetres, Math.Max(GameHeightRange.DefaultScaleMetres, seaLevelMetres + margin + relief * factor));
            return new HeightFit(coastal, lowestMetres, factor, scale, -seaLevelMetres);
        }

        /// <summary>The fitted height relative to the game's sea level of a real height.</summary>
        public double Fit(double realMetres) =>
            Coastal ? realMetres * Factor : (realMetres - _lowest) * Factor + InlandMarginMetres;

        /// <summary>
        /// The grid's fitted heights as little-endian R16 samples under this fit's scale and offset,
        /// in the game's row order (first row is the south edge; grid row 0 is the north edge).
        /// </summary>
        public byte[] EncodeR16(TerrainGrid grid)
        {
            if (grid == null) throw new ArgumentNullException(nameof(grid));
            byte[] raw = new byte[checked(grid.Width * grid.Height * 2)];
            double perMetre = ushort.MaxValue / HeightScaleMetres;
            for (int row = 0; row < grid.Height; row++)
            {
                int gameRow = grid.Height - 1 - row;
                for (int column = 0; column < grid.Width; column++)
                {
                    double q = (Fit(grid[row, column]) - HeightOffsetMetres) * perMetre;
                    // The fit is chosen over every height of both grids (TerrainFit), so this only
                    // absorbs floating-point rounding at the ends.
                    ushort value = (ushort)Math.Max(0d, Math.Min(ushort.MaxValue, Math.Round(q, MidpointRounding.AwayFromZero)));
                    int index = (gameRow * grid.Width + column) * 2;
                    raw[index] = (byte)value;
                    raw[index + 1] = (byte)(value >> 8);
                }
            }
            return raw;
        }
    }
}
