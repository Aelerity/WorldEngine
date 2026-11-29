using System;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Import
{
    /// <summary>Chooses the one vertical fit shared by the playable and surroundings heightmaps.</summary>
    internal static class TerrainFit
    {
        /// <summary>
        /// The <see cref="HeightFit"/> rule applied to both grids, so they meet without a step.
        /// Whether the place is coastal is <paramref name="coastal"/> when given (from the ocean data),
        /// otherwise guessed from the playable heights alone. The range also covers the
        /// surroundings' highest and lowest ground: on a coast their sea floor, so the sea outside
        /// lies below sea level; inland, a lower valley outside lifts the whole place so that the
        /// valley sits the inland margin above sea level instead of being flattened at the bottom
        /// of the range.
        /// </summary>
        public static HeightFit Choose(TerrainGrid playable, TerrainGrid? surroundings, bool? coastal = null, double seaLevelMetres = GameHeightRange.DefaultSeaLevelMetres)
        {
            if (playable == null) throw new ArgumentNullException(nameof(playable));
            TerrainGridStatistics p = playable.Statistics();
            bool isCoastal = coastal ?? CoastDecision.IsCoastal(playable);
            double lowest = p.MinimumMeters, highest = p.MaximumMeters;
            if (surroundings != null)
            {
                TerrainGridStatistics s = surroundings.Statistics();
                highest = Math.Max(highest, s.MaximumMeters);
                lowest = Math.Min(lowest, s.MinimumMeters);
            }
            return HeightFit.Choose(lowest, highest, isCoastal, seaLevelMetres);
        }
    }
}
