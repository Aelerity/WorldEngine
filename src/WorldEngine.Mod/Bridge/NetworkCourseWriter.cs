using System;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>A placeable road prefab entity with the prefab data the writer needs.</summary>
    public sealed class RoadPrefabSelection
    {
        public RoadPrefabSelection(Entity entity, PrefabBase prefab, RoadData road, NetGeometryData geometry, PlaceableNetData placeable)
        {
            Entity = entity;
            Prefab = prefab;
            Road = road;
            Geometry = geometry;
            Placeable = placeable;
        }

        public Entity Entity { get; }
        public PrefabBase Prefab { get; }
        public RoadData Road { get; }
        public NetGeometryData Geometry { get; }
        public PlaceableNetData Placeable { get; }
        public string Name => Prefab == null ? "<unnamed>" : Prefab.name;
    }

    /// <summary>
    /// Emits a network creation definition (CreationDefinition + OwnerDefinition + NetCourse
    /// + Updated), the shape the vanilla net tool emits and the old road writer proved in the
    /// game. The game's tool pipeline turns the definition into nodes and edges.
    /// </summary>
    public sealed class NetworkCourseWriter
    {
        private readonly World _world;

        public NetworkCourseWriter(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
        }

        /// <summary>
        /// Creates one course definition. A negative <paramref name="fixedIndex"/> leaves the
        /// course unfixed.
        /// </summary>
        public Entity CreateDefinition(
            EntityCommandBuffer buffer,
            Entity prefab,
            Bezier4x3 curve,
            Entity startEntity,
            Entity endEntity,
            int randomSeed,
            float2 elevation,
            CoursePosFlags startAdditionalCoursePosFlags,
            CoursePosFlags endAdditionalCoursePosFlags,
            int fixedIndex = -1)
        {
            Entity definition = buffer.CreateEntity();
            buffer.AddComponent(definition, new CreationDefinition
            {
                m_Prefab = prefab,
                m_Flags = CreationFlags.SubElevation,
                m_RandomSeed = randomSeed
            });
            buffer.AddComponent(definition, default(Updated));
            buffer.AddComponent(definition, new OwnerDefinition
            {
                m_Prefab = Entity.Null,
                m_Position = float3.zero,
                m_Rotation = quaternion.identity
            });
            buffer.AddComponent(definition, new NetCourse
            {
                m_Curve = curve,
                m_StartPosition = BuildCoursePos(curve, 0f, startEntity, CoursePosFlags.IsFirst | startAdditionalCoursePosFlags, new float2(elevation.x)),
                m_EndPosition = BuildCoursePos(curve, 1f, endEntity, CoursePosFlags.IsLast | endAdditionalCoursePosFlags, new float2(elevation.y)),
                m_Elevation = elevation,
                m_Length = MathUtils.Length(curve),
                m_FixedIndex = fixedIndex
            });
            return definition;
        }

        public float TerrainHeight(float x, float z)
        {
            TerrainSystem terrainSystem = _world.GetOrCreateSystemManaged<TerrainSystem>();
            TerrainHeightData data = terrainSystem.GetHeightData(true);
            if (!data.isCreated)
                throw new InvalidOperationException("Terrain CPU data is unavailable for road elevation sampling.");
            return TerrainUtils.SampleHeight(ref data, new float3(x, 0f, z));
        }

        private static CoursePos BuildCoursePos(Bezier4x3 curve, float delta, Entity entity, CoursePosFlags flags, float2 elevation)
        {
            return new CoursePos
            {
                m_Entity = entity,
                m_Position = MathUtils.Position(curve, delta),
                m_Rotation = NetUtils.GetNodeRotation(MathUtils.Tangent(curve, delta)),
                m_Elevation = elevation,
                m_CourseDelta = delta,
                m_Flags = flags,
                m_ParentMesh = -1
            };
        }
    }
}
