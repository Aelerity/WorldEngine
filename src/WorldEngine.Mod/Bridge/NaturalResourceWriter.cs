using System;
using System.Collections.Generic;
using System.Globalization;
using Game.Areas;
using Game.Common;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Writes the planned natural resources into the game's resource cells the way the Map
    /// Editor's own resource texture import does (Game.UI.Editor.ResourcePanelSystem.ApplyTexture,
    /// CS2 1.6.4f1): on the main thread, take the cell map for writing
    /// (<c>CellMapSystem&lt;T&gt;.GetData(readOnly: false, out deps)</c>), complete its jobs, set each
    /// cell's base amount (groundwater: amount and maximum), then mark every MapFeatureElement entity
    /// <see cref="Updated"/> so the map tiles' resource totals are recomputed. Then reads the cells
    /// back, and later the map tiles' totals, for the Import report.
    /// <para>
    /// <see cref="Write"/> must run in the tool phase (BeforeModificationRunner), not from a UI
    /// system: Game.Areas.AreaResourceSystem (ModificationEnd) recomputes a map tile's
    /// MapFeatureElement totals only while the tile carries Updated, and CleanUpSystem removes
    /// Updated at the end of every frame, after UIUpdate. Tagged from the UI phase, the tiles were
    /// never recomputed (in-game run 2026-11-12: cells exact, tile ore and fertile land 0).
    /// </para>
    /// </summary>
    internal sealed class NaturalResourceWriter
    {
        private readonly World _world;
        private readonly EntityQuery _mapFeatures;
        private readonly EntityQuery _mapTiles;

        public NaturalResourceWriter(World world)
        {
            _world = world;
            // The same query the editor's resource panel marks Updated after a texture import.
            _mapFeatures = world.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<MapFeatureElement>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            // The tiles the game's natural resources panel adds up
            // (Game.UI.InGame.NaturalResourcesInfoviewUISystem: MapTile + MapFeatureElement, not Native).
            _mapTiles = world.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<MapFeatureElement>(), ComponentType.ReadOnly<MapTile>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Native>() }
            });
        }

        private NaturalResourceSystem? Resources => _world.GetExistingSystemManaged<NaturalResourceSystem>();
        private GroundWaterSystem? GroundWaterCells => _world.GetExistingSystemManaged<GroundWaterSystem>();

        /// <summary>Cells per side of the game's resource map, or 0 when the game has none this mod can write.</summary>
        public int CellsPerSide()
        {
            NaturalResourceSystem? system = Resources;
            return system == null || !system.Enabled ? 0 : system.TextureSize.x;
        }

        /// <summary>
        /// Why the plan cannot be written into this game, or null when it can: the vanilla resource
        /// system is missing or switched off (a larger-map mod replaces it), or its grid is not the
        /// plan's.
        /// </summary>
        public string? Refusal(NaturalResourcesPlan plan)
        {
            NaturalResourceSystem? system = Resources;
            if (system == null) return "the game has no natural-resource system";
            if (!system.Enabled) return "the game's natural-resource system is switched off (another mod may replace it)";
            CellMapData<NaturalResourceCell> data = system.GetData(true, out JobHandle _);
            if (data.m_TextureSize.x != plan.Resolution || data.m_TextureSize.y != plan.Resolution)
                return "the game's resource map has " + data.m_TextureSize.x + " x " + data.m_TextureSize.y + " cells, the plan " + plan.Resolution + " x " + plan.Resolution;
            double covered = data.m_CellSize.x * data.m_TextureSize.x;
            if (Math.Abs(covered - plan.MapSizeMetres) > 1d)
                return "the game's resource map covers " + covered.ToString("0", CultureInfo.InvariantCulture) + " m, the playable area " + plan.MapSizeMetres.ToString("0", CultureInfo.InvariantCulture) + " m";
            if (plan.GroundWater != null)
            {
                GroundWaterSystem? water = GroundWaterCells;
                if (water == null || !water.Enabled) return "the game's groundwater system is missing or switched off";
                CellMapData<GroundWater> w = water.GetData(true, out JobHandle _);
                if (w.m_TextureSize.x != plan.Resolution || w.m_TextureSize.y != plan.Resolution)
                    return "the game's groundwater map has " + w.m_TextureSize.x + " cells per side, the plan " + plan.Resolution;
            }
            return null;
        }

        /// <summary>Writes every planned resource over the whole map. Resources the plan leaves null keep the game's own cells.</summary>
        public void Write(NaturalResourcesPlan plan)
        {
            NaturalResourceSystem system = Resources ?? throw new InvalidOperationException("the game has no natural-resource system");
            CellMapData<NaturalResourceCell> data = system.GetData(false, out JobHandle dependencies);
            dependencies.Complete();
            NativeArray<NaturalResourceCell> cells = data.m_Buffer;
            for (int i = 0; i < cells.Length; i++)
            {
                NaturalResourceCell cell = cells[i];
                if (plan.Fertility != null) cell.m_Fertility = new NaturalResourceAmount { m_Base = plan.Fertility[i] };
                if (plan.Ore != null) cell.m_Ore = new NaturalResourceAmount { m_Base = plan.Ore[i] };
                if (plan.Oil != null) cell.m_Oil = new NaturalResourceAmount { m_Base = plan.Oil[i] };
                cells[i] = cell;
            }
            if (plan.GroundWater != null)
            {
                GroundWaterSystem water = GroundWaterCells ?? throw new InvalidOperationException("the game has no groundwater system");
                CellMapData<GroundWater> w = water.GetData(false, out JobHandle waterDependencies);
                waterDependencies.Complete();
                NativeArray<GroundWater> wells = w.m_Buffer;
                for (int i = 0; i < wells.Length; i++)
                    wells[i] = new GroundWater { m_Amount = (short)plan.GroundWater[i], m_Max = (short)plan.GroundWater[i] };
            }
            if (!_mapFeatures.IsEmptyIgnoreFilter) _world.EntityManager.AddComponent<Updated>(_mapFeatures);
        }

        /// <summary>
        /// Reads the cells back: per resource, cells planned, cells holding the planned amount, cells
        /// differing, and the planned and held totals. One line per resource.
        /// </summary>
        public List<string> Check(NaturalResourcesPlan plan)
        {
            var lines = new List<string>();
            NaturalResourceSystem? system = Resources;
            if (system == null) { lines.Add("Read-back: the natural-resource system is gone"); return lines; }
            CellMapData<NaturalResourceCell> data = system.GetData(true, out JobHandle dependencies);
            dependencies.Complete();
            NativeArray<NaturalResourceCell> cells = data.m_Buffer;
            Compare(lines, "Fertile land", plan.Fertility, cells.Length, i => cells[i].m_Fertility.m_Base);
            Compare(lines, "Ore", plan.Ore, cells.Length, i => cells[i].m_Ore.m_Base);
            Compare(lines, "Oil", plan.Oil, cells.Length, i => cells[i].m_Oil.m_Base);
            if (plan.GroundWater != null && GroundWaterCells != null)
            {
                CellMapData<GroundWater> w = GroundWaterCells.GetData(true, out JobHandle waterDependencies);
                waterDependencies.Complete();
                NativeArray<GroundWater> wells = w.m_Buffer;
                Compare(lines, "Groundwater (maximum)", plan.GroundWater, wells.Length, i => wells[i].m_Max);
                Compare(lines, "Groundwater (amount)", plan.GroundWater, wells.Length, i => wells[i].m_Amount);
            }
            return lines;
        }

        private static void Compare(List<string> lines, string name, ushort[]? planned, int length, Func<int, int> held)
        {
            if (planned == null) { lines.Add(name + " read-back: not written (the game's own cells were left)"); return; }
            int plannedCells = 0, heldCells = 0, equal = 0, differ = 0;
            long plannedTotal = 0, heldTotal = 0;
            for (int i = 0; i < length && i < planned.Length; i++)
            {
                int v = held(i);
                if (planned[i] > 0) plannedCells++;
                if (v > 0) heldCells++;
                plannedTotal += planned[i];
                heldTotal += v;
                if (v == planned[i]) equal++; else differ++;
            }
            lines.Add(name + " read-back: " + plannedCells.ToString("N0", CultureInfo.InvariantCulture) + " cells planned, "
                + heldCells.ToString("N0", CultureInfo.InvariantCulture) + " held by the game; " + equal.ToString("N0", CultureInfo.InvariantCulture) + " of "
                + length.ToString("N0", CultureInfo.InvariantCulture) + " cells exactly as planned, " + differ.ToString("N0", CultureInfo.InvariantCulture)
                + " differ; total " + plannedTotal.ToString("N0", CultureInfo.InvariantCulture) + " planned, " + heldTotal.ToString("N0", CultureInfo.InvariantCulture) + " held"
                + (differ == 0 ? " (written as planned)" : string.Empty));
        }

        /// <summary>The map tiles' resource totals as the game computed them from the cells and the trees (MapFeatureElement by MapFeature).</summary>
        public string MapTileTotals()
        {
            NativeArray<Entity> tiles = _mapTiles.ToEntityArray(Allocator.Temp);
            try
            {
                var features = new[] { MapFeature.FertileLand, MapFeature.Forest, MapFeature.Ore, MapFeature.Oil, MapFeature.GroundWater };
                var totals = new double[features.Length];
                foreach (Entity tile in tiles)
                {
                    DynamicBuffer<MapFeatureElement> buffer = _world.EntityManager.GetBuffer<MapFeatureElement>(tile, true);
                    for (int f = 0; f < features.Length; f++)
                        if ((int)features[f] < buffer.Length) totals[f] += buffer[(int)features[f]].m_Amount;
                }
                var parts = new List<string>();
                for (int f = 0; f < features.Length; f++) parts.Add(features[f] + " " + totals[f].ToString("N0", CultureInfo.InvariantCulture));
                // The fertile total as an area, as NaturalResourceSystem.ResourceAmountToArea converts it
                // (amount x cell area / 10,000): the panel's km² figure.
                NaturalResourceSystem? system = Resources;
                string fertileArea = system == null ? string.Empty
                    : "; fertile land " + (system.ResourceAmountToArea((float)totals[0]) / 1e6).ToString("0.00", CultureInfo.InvariantCulture) + " km²";
                return "Map tile totals as the game's natural resources panel adds them (" + tiles.Length + " tiles, not Native): " + string.Join(", ", parts) + fertileArea;
            }
            finally
            {
                tiles.Dispose();
            }
        }
    }
}
