using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Colossal.Collections;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using WorldEngine.Core.Trees;
using Object = Game.Objects.Object;
using Transform = Game.Objects.Transform;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>One tree prefab the Import may plant.</summary>
    public sealed class TreeSpecies
    {
        public TreeSpecies(string name, Entity prefab, EntityArchetype archetype, bool physical, float3 placementOffset, float heightMetres)
        {
            Name = name; Prefab = prefab; Archetype = archetype; Physical = physical; PlacementOffset = placementOffset;
            Info = new TreeSpeciesInfo(name, heightMetres);
            // Every tree is created directly from this immutable archetype. Inspect it
            // once per species, before any per-instance components are added.
            using var types = archetype.GetComponentTypes();
            HasSeed = TreeWriter.Contains<PseudoRandomSeed>(types);
            HasDecoration = TreeWriter.Contains<Decoration>(types);
            HasColor = TreeWriter.Contains<CustomMeshColor>(types);
            NeedsSurface = physical && !TreeWriter.Contains<Game.Objects.Surface>(types);
        }

        /// <summary>Name, height, class, genus and region, classified by Core's one name table (<see cref="SpeciesNames"/>).</summary>
        public TreeSpeciesInfo Info { get; }

        /// <summary>The prefab's ObjectGeometryData height, NaN without one.</summary>
        public float HeightMetres => Info.HeightMetres;

        /// <summary>What kind of plant it is, for the plan's species choice.</summary>
        public TreeClass Class => Info.Class;

        public string Name { get; }
        public Entity Prefab { get; }
        public EntityArchetype Archetype { get; }
        public bool Physical { get; }
        internal bool HasSeed { get; }
        internal bool HasDecoration { get; }
        internal bool HasColor { get; }
        internal bool NeedsSurface { get; }
        public float3 PlacementOffset { get; }
    }

    /// <summary>
    /// Plants trees: lists the game's tree prefabs and creates final tree objects directly from
    /// each prefab's ObjectData archetype with Transform, PrefabRef and tree state, on the main
    /// thread through the EntityManager, as Real World Maps: Overlay &amp; Builder
    /// (MapOverlay/TerrainBuilder.cs, MIT) does. Heights come from the applied terrain. Trees
    /// already on the map are left alone.
    /// </summary>
    public sealed class TreeWriter
    {
        private readonly World _world;
        private readonly EntityManager _manager;

        public TreeWriter(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _manager = world.EntityManager;
        }

        /// <summary>
        /// The tree prefabs suited to a generic forest, sorted by name so the same plan gives the
        /// same trees: enabled static tree prefabs with a final tree archetype, without
        /// placeholders, dead trees and stumps, and without palms unless the place is warm.
        /// </summary>
        public List<TreeSpecies> FindSpecies(bool warmClimate)
        {
            PrefabSystem prefabs = _world.GetOrCreateSystemManaged<PrefabSystem>();
            var species = new List<TreeSpecies>();
            EntityQuery query = _manager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<TreeData>(), ComponentType.ReadOnly<ObjectData>(), ComponentType.ReadOnly<PrefabData>() },
                None = new[] { ComponentType.ReadOnly<PlaceholderObjectData>() }
            });
            try
            {
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity entity in entities)
                    {
                        if (!_manager.IsComponentEnabled<PrefabData>(entity)) continue;
                        if (!prefabs.TryGetPrefab(entity, out PrefabBase prefab) || !(prefab is StaticObjectPrefab)) continue;
                        string name = prefab.name;
                        if (Has(name, "Dead") || Has(name, "Stump") || (!warmClimate && Has(name, "Palm"))) continue;
                        EntityArchetype archetype = _manager.GetComponentData<ObjectData>(entity).m_Archetype;
                        if (!archetype.Valid || !HasFinalTreeComponents(archetype)) continue;
                        bool hasGeometry = _manager.HasComponent<ObjectGeometryData>(entity);
                        ObjectGeometryData geometry = hasGeometry ? _manager.GetComponentData<ObjectGeometryData>(entity) : default;
                        bool physical = hasGeometry && (geometry.m_Flags & GeometryFlags.Physical) != 0;
                        float height = hasGeometry ? geometry.m_Size.y : float.NaN;
                        float3 offset = _manager.HasComponent<PlaceableObjectData>(entity)
                            ? _manager.GetComponentData<PlaceableObjectData>(entity).m_PlacementOffset : float3.zero;
                        species.Add(new TreeSpecies(name, entity, archetype, physical, offset, height));
                    }
                }
            }
            finally { query.Dispose(); }
            return species.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Prefab.Index).ToList();
        }

        /// <summary>
        /// Plants the plan's trees from <paramref name="start"/> up to, not including, <paramref name="end"/>.
        /// <paramref name="infos"/> holds each species' <see cref="TreeSpecies.Info"/>, in the same order, and is the same instance for every batch.
        /// Must run before the game's ModificationSystem in the frame (see <see cref="BeforeModificationRunner"/>):
        /// the trees are drawn only once Game.Objects.SearchSystem has seen their Created tag.
        /// Trees whose plan index is a multiple of <paramref name="sampleEvery"/> are added to <paramref name="samples"/>.
        /// </summary>
        public void Plant(TreesPlan plan, int start, int end, IReadOnlyList<TreeSpecies> species, IReadOnlyList<TreeSpeciesInfo> infos, int sampleEvery, List<Entity> samples)
        {
            if (species.Count == 0) throw new InvalidOperationException("there are no tree prefabs to plant");
            TerrainHeightData heights = _world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
            if (!heights.isCreated || heights.heights.Length == 0)
                throw new InvalidOperationException("the terrain heights are not available");
            for (int i = start; i < end; i++)
            {
                TreeSpecies kind = species[plan.Species(i, infos)];
                quaternion rotation = quaternion.RotateY(plan.RotationRadians(i));
                float x = plan.X(i), z = plan.Z(i);
                var position = new float3(x, TerrainUtils.SampleHeight(ref heights, new float3(x, 0f, z)) + kind.PlacementOffset.y, z);
                position += math.forward(rotation) * kind.PlacementOffset.z;

                Entity entity = _manager.CreateEntity(kind.Archetype);
                _manager.SetComponentData(entity, new Transform(position, rotation));
                _manager.SetComponentData(entity, new PrefabRef { m_Prefab = kind.Prefab });
                _manager.SetComponentData(entity, ObjectUtils.InitializeTreeState(plan.Age(i)));
                if (kind.HasSeed)
                    _manager.SetComponentData(entity, new PseudoRandomSeed(plan.VariationSeed(i)));
                if (kind.HasDecoration)
                    _manager.SetComponentEnabled<Decoration>(entity, false);
                if (kind.HasColor)
                    _manager.SetComponentEnabled<CustomMeshColor>(entity, false);
                if (kind.NeedsSurface)
                    _manager.AddComponent<Game.Objects.Surface>(entity);
                if (sampleEvery > 0 && i % sampleEvery == 0) samples.Add(entity);
            }
        }

        /// <summary>
        /// A self-check after planting, for the log: the sample trees' positions against the terrain
        /// height there, whether each is in the static object search tree the renderer culls from
        /// (Game.Objects.SearchSystem / Game.Rendering.PreCullingSystem), and how many entities the
        /// game's tree query finds. Returns the line and how many samples are in the search tree.
        /// </summary>
        public string Check(IReadOnlyList<Entity> samples, EntityQuery trees, out int searchable)
        {
            TerrainHeightData heights = _world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
            NativeQuadTree<Entity, QuadTreeBoundsXZ> tree = _world.GetOrCreateSystemManaged<Game.Objects.SearchSystem>().GetStaticSearchTree(true, out JobHandle dependencies);
            dependencies.Complete();
            var text = new System.Text.StringBuilder();
            searchable = 0;
            int alive = 0;
            foreach (Entity entity in samples)
            {
                if (!_manager.Exists(entity) || !_manager.HasComponent<Transform>(entity))
                {
                    text.Append("; ").Append(entity).Append(" gone");
                    continue;
                }
                alive++;
                float3 p = _manager.GetComponentData<Transform>(entity).m_Position;
                float ground = heights.isCreated ? TerrainUtils.SampleHeight(ref heights, p) : float.NaN;
                bool inTree = tree.TryGet(entity, out _);
                if (inTree) searchable++;
                text.Append("; (").Append(p.x.ToString("0.0", CultureInfo.InvariantCulture)).Append(", ")
                    .Append(p.y.ToString("0.00", CultureInfo.InvariantCulture)).Append(", ")
                    .Append(p.z.ToString("0.0", CultureInfo.InvariantCulture)).Append(") ground ")
                    .Append(ground.ToString("0.00", CultureInfo.InvariantCulture)).Append(inTree ? " in search tree" : " NOT in search tree");
            }
            return "trees check: " + trees.CalculateEntityCount().ToString(CultureInfo.InvariantCulture) + " entities match the game's tree query; "
                + searchable + " of " + alive + " sample trees are in the static search tree the renderer culls from" + text;
        }

        private static bool Has(string name, string part) => name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool HasFinalTreeComponents(EntityArchetype archetype)
        {
            using (NativeArray<ComponentType> types = archetype.GetComponentTypes())
                return Contains<Object>(types) && Contains<Static>(types) && Contains<Tree>(types)
                    && Contains<Plant>(types) && Contains<Transform>(types) && Contains<PrefabRef>(types);
        }

        internal static bool Contains<T>(NativeArray<ComponentType> types)
            where T : unmanaged
        {
            TypeIndex target = TypeManager.GetTypeIndex<T>();
            for (int i = 0; i < types.Length; i++)
                if (types[i].TypeIndex == target) return true;
            return false;
        }
    }
}
