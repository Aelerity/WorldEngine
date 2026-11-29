using System;
using System.Collections.Generic;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using WorldEngine.Core.Roads;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Read-only inspection of the game's walking and cycling paths (PathwayPrefab: PathwayData on
    /// the net prefab, verified in 1.6.4f1), chosen by what their lanes carry, never by name. Only
    /// prefabs that ship with the game and can be drawn as ordinary paths are listed: markers
    /// (MarkerNetData, GeometryFlags.Marker), shoreline and floating ones (quays, piers) and
    /// upgrades are left out; bridges that must be elevated are listed as not building on ground.
    /// Creates no entities.
    /// </summary>
    public sealed class PathPrefabCapabilityInspector
    {
        private readonly World _world;

        public PathPrefabCapabilityInspector(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
        }

        /// <summary>The path prefab with this stable identity, when it is one of <see cref="Describe"/>'s.</summary>
        public bool TryResolveStablePrefab(string stablePrefabId, out Entity entity)
        {
            entity = Entity.Null;
            if (string.IsNullOrWhiteSpace(stablePrefabId)) return false;
            PrefabSystem prefabs = PrefabSystem();
            EntityQuery query = PathQuery(_world.EntityManager);
            try
            {
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                    for (int i = 0; i < entities.Length; i++)
                    {
                        if (!prefabs.TryGetPrefab(entities[i], out PrefabBase prefab) || prefab == null) continue;
                        if (!StringComparer.Ordinal.Equals(prefab.GetPrefabID().ToString(), stablePrefabId)) continue;
                        if (Type(entities[i], prefab) == null) return false;
                        entity = entities[i];
                        return true;
                    }
                return false;
            }
            finally { query.Dispose(); }
        }

        /// <summary>Every drawable path prefab that ships with the game.</summary>
        public IReadOnlyList<PathType> Describe()
        {
            PrefabSystem prefabs = PrefabSystem();
            EntityQuery query = PathQuery(_world.EntityManager);
            try
            {
                var types = new Dictionary<string, PathType>(StringComparer.Ordinal);
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                    for (int i = 0; i < entities.Length; i++)
                    {
                        PrefabBase prefab;
                        try { if (!prefabs.TryGetPrefab(entities[i], out prefab)) prefab = null!; }
                        catch (Exception) { prefab = null!; }
                        if (prefab == null) continue;
                        PathType? type = Type(entities[i], prefab);
                        if (type != null && !types.ContainsKey(type.PrefabId)) types.Add(type.PrefabId, type);
                    }
                return new List<PathType>(types.Values);
            }
            finally { query.Dispose(); }
        }

        private PrefabSystem PrefabSystem() => _world.GetExistingSystemManaged<PrefabSystem>()
            ?? throw new InvalidOperationException("Current prefab registry is unavailable.");

        private static EntityQuery PathQuery(EntityManager manager) => manager.CreateEntityQuery(
            ComponentType.ReadOnly<PrefabData>(),
            ComponentType.ReadOnly<NetData>(),
            ComponentType.ReadOnly<PlaceableNetData>(),
            ComponentType.ReadOnly<PathwayData>(),
            ComponentType.ReadOnly<NetGeometryData>());

        private PathType? Type(Entity entity, PrefabBase prefab)
        {
            if (!RoadPrefabOriginInspector.Observe(prefab).DefaultEligible) return null;
            EntityManager manager = _world.EntityManager;
            if (manager.HasComponent<MarkerNetData>(entity)) return null;
            NetGeometryData geometry = manager.GetComponentData<NetGeometryData>(entity);
            PlaceableNetData placeable = manager.GetComponentData<PlaceableNetData>(entity);
            if ((geometry.m_Flags & GeometryFlags.Marker) != 0) return null;
            if ((placeable.m_PlacementFlags & (PlacementFlags.IsUpgrade | PlacementFlags.UpgradeOnly | PlacementFlags.ShoreLine | PlacementFlags.Floating)) != 0) return null;
            if (!(geometry.m_DefaultWidth > 0f) || float.IsInfinity(geometry.m_DefaultWidth)) return null;
            bool requireElevated = (geometry.m_Flags & GeometryFlags.RequireElevated) != 0;
            bool onGround = !requireElevated && placeable.m_ElevationRange.min <= 0f && placeable.m_ElevationRange.max >= 0f;

            // Lanes of the default composition: pedestrian lanes (PedestrianLaneData on the lane
            // prefab) and bicycle-only lanes (LaneFlags.BicyclesOnly) by direction.
            int walk = 0, forward = 0, backward = 0;
            bool known = RoadPrefabCapabilityInspector.VisitDefaultCompositionLanes(manager, entity, (lane, flags, sectionInverts) =>
            {
                if (manager.HasComponent<PedestrianLaneData>(lane)) walk++;
                else if ((flags & LaneFlags.BicyclesOnly) != 0)
                {
                    if ((flags & LaneFlags.Twoway) != 0) { forward++; backward++; }
                    else if (sectionInverts || (flags & LaneFlags.Invert) != 0) backward++;
                    else forward++;
                }
            });
            float minEdge = geometry.m_EdgeLengthRange.min;
            // Ticket #95: the slope the game keeps a ground path within (NetInitializeSystem copies the
            // prefab's m_MaxSlopeSteepness, 0 when under 0.001: no limit), for Core's PathTerrain.
            float slope = geometry.m_MaxSlopeSteepness;
            return new PathType(prefab.GetPrefabID().ToString(), geometry.m_DefaultWidth,
                known ? walk : (int?)null, known ? forward : (int?)null, known ? backward : (int?)null, onGround,
                minEdge >= 0f && !float.IsInfinity(minEdge) ? (double?)minEdge : null,
                slope >= 0f && !float.IsInfinity(slope) && !float.IsNaN(slope) ? (double?)slope : null);
        }
    }
}
