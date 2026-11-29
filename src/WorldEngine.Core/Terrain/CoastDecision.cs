namespace WorldEngine.Core.Terrain
{
    /// <summary>
    /// Decides whether a place is on the coast, so that real sea level is placed at the game's sea
    /// level, or inland, so that its lowest land is lifted above it. OpenStreetMap ocean data
    /// decides when it could be downloaded; otherwise the elevation data is read for a guess.
    /// </summary>
    public static class CoastDecision
    {
        /// <param name="grid">The sampled real heights.</param>
        /// <param name="seaFromWaterData">Whether the water data has ocean in the map area, or null when it failed.</param>
        public static bool IsCoastal(TerrainGrid grid, bool? seaFromWaterData) => seaFromWaterData ?? IsCoastal(grid);

        /// <summary>The outer share of the map, on each side, that counts as near the edge.</summary>
        private const double EdgeBandShare = 0.1d;

        /// <summary>The share of edge-band cells at or below 0 m that makes a place coastal.</summary>
        private const double SeaShare = 0.02d;

        /// <summary>The elevation-only guess: enough of the map's edge band lies at or below 0 m.</summary>
        public static bool IsCoastal(TerrainGrid grid)
        {
            int bandRows = (int)(grid.Height * EdgeBandShare), bandColumns = (int)(grid.Width * EdgeBandShare);
            long band = 0, sea = 0;
            for (int row = 0; row < grid.Height; row++)
            {
                bool edgeRow = row < bandRows || row >= grid.Height - bandRows;
                for (int column = 0; column < grid.Width; column++)
                {
                    if (!edgeRow && column >= bandColumns && column < grid.Width - bandColumns) continue;
                    band++;
                    if (grid[row, column] <= 0f) sea++;
                }
            }
            return band > 0 && sea >= band * SeaShare;
        }
    }
}
