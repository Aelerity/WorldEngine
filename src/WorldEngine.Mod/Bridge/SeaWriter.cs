using System;
using Game.Simulation;
using Unity.Entities;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Lets the game's own sea fill the carved sea floor. The sea needs no water sources: the
    /// game keeps everything its sea propagation reaches below <c>WaterSystem.SeaLevel</c> under
    /// water. Verified in the installed game (CS2 1.6.4f1, Game.dll, read with ilspycmd on
    /// 2026-11-11): <c>WaterSystem.Reset()</c> clears the water texture;
    /// <c>WaterSystem.UpdateSeaLevel()</c> sets the sea-level-changed flag, and on the next water
    /// update the simulation removes the sea water, re-evaluates sea propagation over the current
    /// terrain and restores the sea (<c>RemoveWaterInSea</c>, <c>EvaluateSeaPropagation</c>,
    /// <c>RestoreWaterInSea</c>). Same order as Real World Maps: Overlay &amp; Builder
    /// (TerrainBuilder.Apply and SeedWater, MIT): reset before the heightmap write, refill the
    /// sea a few frames after it.
    /// </summary>
    public sealed class SeaWriter
    {
        private readonly WaterSystem _water;

        public SeaWriter(World world)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            _water = world.GetOrCreateSystemManaged<WaterSystem>();
        }

        /// <summary>True on maps that still use the old water sources, whose sea behaves differently.</summary>
        public bool UsesLegacyWater => _water.UseLegacyWaterSources;

        /// <summary>The map's sea level in game metres (absolute world height).</summary>
        public float SeaLevel => _water.SeaLevel;

        /// <summary>Removes the previous map's water so it does not run over the new ground.</summary>
        public void ClearWater() => _water.Reset();

        /// <summary>Brings the sea back over the new ground at the map's sea level.</summary>
        public void RefillSea() => _water.UpdateSeaLevel();
    }
}
