using System.Collections.Generic;
using System.Linq;
using Game.Areas;
using Game.Common;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Extends the map's starting tiles to planned water, so the game lists the map under New Game
    /// (ticket 185). The starting tiles are the entities in MapTileSystem.GetStartTiles(); the Map
    /// Editor's own tile selection rewrites that list and marks the tiles Updated
    /// (Game.Tools.SelectionToolSystem.UpdateStartTilesJob, CS2 1.6.4f1), and so does this.
    /// </summary>
    internal static class StartTilesWriter
    {
        /// <summary>A line for the Import report, or null when nothing was changed.</summary>
        public static string? ExtendToWater(World world, WaterPlan water)
        {
            MapTileSystem? system = world.GetExistingSystemManaged<MapTileSystem>();
            if (system == null) return null;
            EntityManager manager = world.EntityManager;
            EntityQuery query = manager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<MapTile>(), ComponentType.ReadOnly<Geometry>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            var byTile = new Dictionary<(int X, int Z), Entity>();
            var tileOf = new Dictionary<Entity, (int X, int Z)>();
            NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                Geometry geometry = manager.GetComponentData<Geometry>(entity);
                float3 centre = (geometry.m_Bounds.min + geometry.m_Bounds.max) / 2f;
                (int X, int Z) tile = StartTiles.TileAt(centre.x, centre.z);
                byTile[tile] = entity;
                tileOf[entity] = tile;
            }
            entities.Dispose();
            query.Dispose();

            NativeList<Entity> start = system.GetStartTiles();
            var current = new List<(int X, int Z)>();
            for (int i = 0; i < start.Length; i++)
                if (tileOf.TryGetValue(start[i], out (int X, int Z) tile)) current.Add(tile);
            IReadOnlyList<(int X, int Z)> added = StartTiles.ToWater(current, StartTiles.WetTiles(water));
            Entity[] tiles = added.Where(byTile.ContainsKey).Select(t => byTile[t]).ToArray();
            // Every tile of the line or none: a broken line would leave the water tile apart from the rest.
            if (tiles.Length == 0 || tiles.Length != added.Count) return null;
            foreach (Entity tile in tiles)
            {
                start.Add(tile);
                manager.AddComponent<Updated>(tile);
            }
            return "Starting tiles: " + tiles.Length + " added in a line from the nine centre tiles to the nearest planned water, so the map has water in its starting area and the game lists it under New Game";
        }
    }
}