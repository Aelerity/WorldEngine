using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using Attached = Game.Objects.Attached;
using NetObjectComponent = Game.Objects.NetObject;
using ObjectTransform = Game.Objects.Transform;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>Marks the definitions this system emitted, so it destroys only its own.</summary>
    public struct WorldEngineNodeObjectDefinition : IComponentData
    {
    }

    /// <summary>Which node objects a pass places: cul-de-sacs on road ends, or roundabouts on junctions.</summary>
    public sealed class NodeObjectKind
    {
        private NodeObjectKind(string name, string plural, bool deadEnd, Func<string, NetObjectData, bool> isPrefab, Func<string, NetObjectData, Game.Objects.PlacementFlags, bool> isUsable)
        {
            Name = name; Plural = plural; DeadEnd = deadEnd; IsPrefab = isPrefab; IsUsable = isUsable;
        }

        /// <summary>"cul-de-sac": the word in log lines.</summary>
        public string Name { get; }

        /// <summary>"Cul-de-sacs": the progress line.</summary>
        public string Plural { get; }

        /// <summary>True: the node must be a road end (one road); false: a junction (two roads or more).</summary>
        public bool DeadEnd { get; }

        /// <summary>Whether a net object prefab (its name and NetObjectData) is listed in the log with this kind's objects.</summary>
        public Func<string, NetObjectData, bool> IsPrefab { get; }

        /// <summary>Whether a listed prefab (with its placement flags) may be placed as one of this kind's objects.</summary>
        public Func<string, NetObjectData, Game.Objects.PlacementFlags, bool> IsUsable { get; }

        /// <summary>The game's turning circles, CulDeSac{Small..XL}{01,02,03}, on road ends.</summary>
        public static readonly NodeObjectKind CulDeSac = new NodeObjectKind("cul-de-sac", "Cul-de-sacs", true,
            (name, _) => name.StartsWith("CulDeSac", StringComparison.Ordinal), (_, _, _) => true);

        /// <summary>
        /// The game's roundabouts on junctions. The log lists every net object, cul-de-sacs excepted,
        /// whose composition flags make its node a roundabout (CompositionFlags.General.Roundabout) or
        /// whose name says Roundabout. Only the real roundabouts are placed: those that need a car road
        /// (NetObjectData.m_RequireRoad has RoadTypes.Car) and are not placed on a road's edge
        /// (no PlacementFlags.RoadEdge). In 1.6.4f1 that is {Small,Medium,Large,XL}Roundabout01..10;
        /// it leaves out the power-line pylons and the clock tower (require no road) and the vertical
        /// pillars (require no road, placed on the road edge), which carry the flag too.
        /// </summary>
        public static readonly NodeObjectKind Roundabout = new NodeObjectKind("roundabout", "Roundabouts", false,
            (name, data) => !name.StartsWith("CulDeSac", StringComparison.Ordinal)
                && ((data.m_CompositionFlags.m_General & CompositionFlags.General.Roundabout) != 0 || name.IndexOf("Roundabout", StringComparison.OrdinalIgnoreCase) >= 0),
            (name, data, placement) => (data.m_CompositionFlags.m_General & CompositionFlags.General.Roundabout) != 0
                && (data.m_RequireRoad & RoadTypes.Car) != 0 && (placement & Game.Objects.PlacementFlags.RoadEdge) == 0);
    }

    /// <summary>
    /// Places the game's node objects (cul-de-sacs on built dead-end nodes, roundabouts on built
    /// junction nodes) after every road pass, the way the vanilla object tool places a node
    /// object, and logs and reports what the game did with each one. One pass at a time.
    /// </summary>
    /// <remarks>
    /// <para>Verified in the installed Game.dll (1.6.4f1):</para>
    /// <list type="bullet">
    /// <item>A cul-de-sac or roundabout is a static object prefab with the NetObject component.
    /// NetObject.Initialize sets PlacementFlags.NetObject, RoadNode when its composition flags
    /// (NetObjectData) touch the node mask, and Attached; m_NodeOffset becomes
    /// PlaceableObjectData.m_PlacementOffset.z.</item>
    /// <item>ObjectToolSystem snaps such an object onto a node (SnapNode: the node's position plus
    /// its lowest surface height, the node's rotation). ObjectToolBaseSystem.UpdateObject then emits a
    /// CreationDefinition (the prefab, flag Attach, no m_Attached) with an ObjectDefinition, and
    /// UpdateAttachedParent emits a second definition re-coursing the node (original = node, a
    /// course starting and ending on it) so the node is in the preview too.</item>
    /// <item>GenerateObjectsSystem gives the temporary object an Attached with no parent;
    /// Game.Objects.AttachSystem.FindParent then attaches it to the temporary node whose bounds it
    /// touches (RoadNode-only objects need no minimum number of roads at the node).</item>
    /// <item>CompositionSelectSystem.GetSubObjectFlags(node) ors the node-mask flags of the node's
    /// attached net objects into the node composition; GeometrySystem grows the node to the
    /// object's footprint (half its size plus 1 m) and NetComponentsSystem adds Game.Net.Roundabout
    /// with the ring radius when the composition has General.Roundabout; GeometrySystem then sizes
    /// the ring with NetCompositionHelpers.CalculateRoundaboutSize and trims the roads to it.</item>
    /// </list>
    /// <para>Cul-de-sacs were verified in the game on 2026-11-12 (406 of 414 in Davis). Nothing about
    /// the prefabs' own sizes is known offline, so <see cref="Begin"/> logs every prefab of the
    /// kind with its NetObjectData, placement flags and size, and <see cref="Verify"/> logs per
    /// object whether it is attached, the node's composition flags and the Roundabout radius.
    /// Placement errors stay on: a refused object leaves the plain node and is reported with the
    /// game's error types.</para>
    /// </remarks>
    public sealed partial class NodeObjectSystem : ToolBaseSystem
    {
        private const int BatchSize = 32;
        private const int PreviewTimeoutFrames = 120;
        private const int ApplyTimeoutFrames = 300;
        private const int VerifyFrames = 3;

        /// <summary>A built node this close (metres, horizontally) to a planned node is that node.</summary>
        public const float MatchMetres = 3f;

        private enum Stage { Idle, Emit, WaitPreview, WaitApplied, Verify }

        private ToolOutputBarrier _barrier = null!;
        private PrefabSystem _prefabs = null!;
        private EntityQuery _definitions;
        private EntityQuery _nodes;
        private EntityQuery _tempNodes;
        private EntityQuery _tempObjects;
        private EntityQuery _builtObjects;
        private EntityQuery _tempErrors;
        private EntityQuery _icons;
        private EntityQuery _netObjectPrefabs;
        private ToolBaseSystem? _previousTool;

        private Stage _stage = Stage.Idle;
        private NodeObjectKind _kind = NodeObjectKind.CulDeSac;
        private readonly Dictionary<string, Entity> _prefabByName = new Dictionary<string, Entity>(StringComparer.Ordinal);
        // Half the larger horizontal side of each prefab with geometry: the island the game grows the node to (plus 1 m).
        private readonly Dictionary<string, float> _footprintRadius = new Dictionary<string, float>(StringComparer.Ordinal);
        // Listed prefabs that may be placed (IsUsable).
        private readonly HashSet<string> _usable = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<Item> _queue = new List<Item>();
        private readonly List<Item> _batch = new List<Item>();
        private readonly Dictionary<IPlannedNodeObject, string> _notApplied = new Dictionary<IPlannedNodeObject, string>();
        private readonly HashSet<IPlannedNodeObject> _alone = new HashSet<IPlannedNodeObject>();
        private int _total;
        private int _applied;
        private int _frames;
        private int _previewFrames;
        private int _settleFrames;
        private bool _stopRequested;

        public override string toolID => "WorldEngine.NodeObjects";

        public bool IsBusy => _stage != Stage.Idle;

        /// <summary>Objects of the last pass the game did not place, with the reason.</summary>
        public IReadOnlyDictionary<IPlannedNodeObject, string> NotApplied => _notApplied;

        public int Applied => _applied;

        public string Progress => _kind.Plural + ": " + _applied + " of " + _total + " placed" + (_notApplied.Count > 0 ? ", " + _notApplied.Count + " not placed" : string.Empty);

        protected override void OnCreate()
        {
            base.OnCreate();
            _barrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            _prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            _definitions = GetEntityQuery(ComponentType.ReadOnly<WorldEngineNodeObjectDefinition>());
            _nodes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<ConnectedEdge>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            _tempNodes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            _tempObjects = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<NetObjectComponent>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            _builtObjects = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<NetObjectComponent>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<ObjectTransform>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            _tempErrors = GetEntityQuery(ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Temp>());
            _icons = GetEntityQuery(ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>());
            _netObjectPrefabs = GetEntityQuery(ComponentType.ReadOnly<NetObjectData>(), ComponentType.ReadOnly<PrefabData>());
        }

        protected override void OnDestroy()
        {
            try { Abandon("the game shut World Engine down"); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not restore the active tool after placing node objects: " + ex); }
            base.OnDestroy();
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Abandon("the map was unloaded");
        }

        /// <summary>Starts placing a plan's node objects of one kind; main thread only.</summary>
        public void Begin(IReadOnlyList<IPlannedNodeObject> items, NodeObjectKind kind)
        {
            if (items == null) throw new ArgumentNullException(nameof(items));
            if (_stage != Stage.Idle) throw new InvalidOperationException("Node objects are already being placed.");
            _kind = kind ?? throw new ArgumentNullException(nameof(kind));
            _queue.Clear(); _batch.Clear(); _notApplied.Clear(); _alone.Clear();
            _applied = 0; _frames = 0; _settleFrames = 0; _stopRequested = false;
            _total = items.Count;
            FindPrefabs();
            Dictionary<IPlannedNodeObject, Entity> found = FindNodes(items);
            foreach (IPlannedNodeObject c in items)
            {
                List<string> candidates = Candidates(c);
                if (candidates.Count == 0) { NotPlaced(c, "not placed: the game has no " + _kind.Name + " object (looked for " + string.Join(", ", c.PrefabCandidates()) + ")"); continue; }
                if (!found.TryGetValue(c, out Entity node)) { NotPlaced(c, "not placed: no " + (_kind.DeadEnd ? "road end" : "junction") + " was found there after the roads were built (the game refused or moved the road)"); continue; }
                int roads = EntityManager.GetBuffer<ConnectedEdge>(node, true).Length;
                if (_kind.DeadEnd ? roads != 1 : roads < 2) { NotPlaced(c, "not placed: the game built no " + (_kind.DeadEnd ? "road end" : "junction") + " there (" + roads + " roads meet at the node)"); continue; }
                _queue.Add(new Item(c, node, candidates, _prefabByName));
            }
            Import.ImportLog.Write(_kind.Name + "s start: " + _total + " planned, " + _queue.Count + " nodes found in the game, " + _notApplied.Count + " not placed before trying");
            if (_queue.Count == 0) return;
            _previousTool = m_ToolSystem.activeTool;
            m_ToolSystem.activeTool = this;
            applyMode = ApplyMode.None;
            _stage = Stage.Emit;
        }

        // The prefabs to try for one object, best first; the next is tried when the game refuses one.
        // Cul-de-sacs: the plan's names in its order. Roundabouts: per planned size (the planned one,
        // then each smaller), the plan's name (SmallRoundabout01), else another usable prefab of that
        // family (SmallRoundabout02), else the usable prefab whose island is nearest that size's.
        private List<string> Candidates(IPlannedNodeObject c)
        {
            if (!(c is PlannedRoundabout)) return c.PrefabCandidates().Where(_prefabByName.ContainsKey).ToList();
            var result = new List<string>();
            foreach (string name in c.PrefabCandidates())
            {
                string family = name.EndsWith("01", StringComparison.Ordinal) ? name.Substring(0, name.Length - 2) : name;
                string? pick = _usable.Contains(name) ? name
                    : _usable.Where(n => n.StartsWith(family, StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal).FirstOrDefault();
                if (pick == null && Enum.TryParse(family.Replace("Roundabout", string.Empty), out RoundaboutSize size))
                {
                    double island = RoundaboutObjects.IslandRadius(size);
                    pick = _usable.Where(_footprintRadius.ContainsKey).OrderBy(n => math.abs(_footprintRadius[n] - island)).ThenBy(n => n, StringComparer.Ordinal).FirstOrDefault();
                }
                if (pick != null && !result.Contains(pick)) result.Add(pick);
            }
            return result;
        }

        /// <summary>Stops between batches; the objects not yet placed are reported.</summary>
        public void RequestStop() => _stopRequested = true;

        /// <summary>Stops at once and puts the active tool back.</summary>
        public void Abandon(string reason)
        {
            if (_stage == Stage.Idle) return;
            try { DestroyDefinitions(); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not remove its " + _kind.Name + " definitions: " + ex); }
            NotApplyRest("not placed: " + reason);
            Finish();
        }

        public override PrefabBase GetPrefab() => null!;

        public override bool TrySetPrefab(PrefabBase prefab) => false;

        /// <summary>
        /// Makes this the game's active tool again while it has work. The game runs OnUpdate only for the
        /// active tool, so once Photo Mode or another editor tool takes over, the line in OnUpdate that
        /// takes it back never runs and the Import stalls for good; the Import calls this every frame.
        /// </summary>
        public void KeepActiveTool()
        {
            if (_stage != Stage.Idle && m_ToolSystem != null && m_ToolSystem.activeTool != this) m_ToolSystem.activeTool = this;
        }

        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            if (_stage == Stage.Idle) return inputDeps;
            if (m_ToolSystem.activeTool != this) m_ToolSystem.activeTool = this;
            try
            {
                switch (_stage)
                {
                    case Stage.Emit: Emit(); break;
                    case Stage.WaitPreview: WaitPreview(); break;
                    case Stage.WaitApplied: WaitApplied(); break;
                    case Stage.Verify: Verify(); break;
                }
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine " + _kind.Name + "s failed: " + ex);
                NotApplyRest("not placed: " + ex.Message);
                try { Discard(); }
                catch (Exception clear)
                {
                    Mod.Log.Error("WorldEngine could not clear the " + _kind.Name + " preview: " + clear);
                    Finish();
                }
            }
            return inputDeps;
        }

        // Every prefab of the kind, logged with what the game says about it: the trial's evidence.
        private void FindPrefabs()
        {
            _prefabByName.Clear();
            _footprintRadius.Clear();
            _usable.Clear();
            var lines = new List<string>();
            using (NativeArray<Entity> entities = _netObjectPrefabs.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (!_prefabs.TryGetPrefab(entity, out PrefabBase prefab) || prefab == null) continue;
                    NetObjectData data = EntityManager.GetComponentData<NetObjectData>(entity);
                    if (!_kind.IsPrefab(prefab.name, data) || _prefabByName.ContainsKey(prefab.name)) continue;
                    _prefabByName.Add(prefab.name, entity);
                    PlaceableObjectData place = EntityManager.HasComponent<PlaceableObjectData>(entity) ? EntityManager.GetComponentData<PlaceableObjectData>(entity) : default;
                    bool usable = _kind.IsUsable(prefab.name, data, place.m_Flags);
                    if (usable) _usable.Add(prefab.name);
                    string size = "no geometry";
                    if (EntityManager.HasComponent<Game.Prefabs.ObjectGeometryData>(entity))
                    {
                        float3 s = EntityManager.GetComponentData<Game.Prefabs.ObjectGeometryData>(entity).m_Size;
                        _footprintRadius[prefab.name] = math.cmax(s.xz) * 0.5f;
                        size = Format(s) + ", island radius " + _footprintRadius[prefab.name].ToString("0.0", CultureInfo.InvariantCulture) + " m";
                    }
                    lines.Add(prefab.name + " [composition " + data.m_CompositionFlags.m_General + " / left " + data.m_CompositionFlags.m_Left + " / right " + data.m_CompositionFlags.m_Right
                        + "; requires road " + data.m_RequireRoad + "; placement " + place.m_Flags + "; node offset " + place.m_PlacementOffset.z.ToString("0.##", CultureInfo.InvariantCulture)
                        + "; size " + size + (usable ? string.Empty : "; not placed by WorldEngine") + "]");
                }
            }
            Import.ImportLog.Write(_kind.Name + " prefabs in the game (" + lines.Count + "): " + (lines.Count == 0 ? "none" : string.Join("; ", lines.OrderBy(l => l, StringComparer.Ordinal))));
        }

        private void Emit()
        {
            if (_settleFrames > 0) { _settleFrames--; return; }
            applyMode = ApplyMode.None;
            if (_batch.Count == 0 && _stopRequested) { NotApplyRest("not placed: the Import was cancelled first"); Finish(); return; }
            if (_batch.Count == 0) TakeBatch();
            if (_batch.Count == 0) { Finish(); return; }

            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            for (int i = _batch.Count - 1; i >= 0; i--)
            {
                Item item = _batch[i];
                if (!EntityManager.Exists(item.Node) || !EntityManager.HasComponent<Node>(item.Node) || EntityManager.HasComponent<Deleted>(item.Node))
                {
                    NotPlaced(item.Plan, "not placed: the node was replaced after the roads were built");
                    _batch.RemoveAt(i);
                    continue;
                }
                EmitObject(buffer, item);
            }
            if (_batch.Count == 0) return;
            _stage = Stage.WaitPreview;
            _frames = 0; _previewFrames = 0;
        }

        // Up to BatchSize nodes in plan order whose nodes, roads and neighbouring nodes do not overlap.
        private void TakeBatch()
        {
            var used = new HashSet<Entity>();
            for (int i = 0; i < _queue.Count && _batch.Count < BatchSize; i++)
            {
                bool alone = _alone.Contains(_queue[i].Plan);
                if (alone && _batch.Count > 0) continue;
                List<Entity> near = Neighbourhood(_queue[i].Node);
                if (near.Any(used.Contains)) continue;
                used.UnionWith(near);
                _batch.Add(_queue[i]);
                _queue.RemoveAt(i--);
                if (alone) break;
            }
        }

        private List<Entity> Neighbourhood(Entity node)
        {
            var result = new List<Entity> { node };
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node)) return result;
            DynamicBuffer<ConnectedEdge> edges = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
            {
                Entity edge = edges[i].m_Edge;
                result.Add(edge);
                if (!EntityManager.HasComponent<Edge>(edge)) continue;
                Edge e = EntityManager.GetComponentData<Edge>(edge);
                result.Add(e.m_Start == node ? e.m_End : e.m_Start);
            }
            return result;
        }

        // ObjectToolBaseSystem.UpdateObject for a net object snapped to a node, plus UpdateAttachedParent's node course.
        private void EmitObject(EntityCommandBuffer buffer, Item item)
        {
            Node node = EntityManager.GetComponentData<Node>(item.Node);
            float3 position = node.m_Position;
            float surface = LowestSurfaceHeight(item.Node);
            if (surface < float.MaxValue) position.y += surface;
            int parentMesh = -1;
            float elevation = 0f;
            if (EntityManager.HasComponent<Game.Net.Elevation>(item.Node))
            {
                parentMesh = 0;
                elevation = math.csum(EntityManager.GetComponentData<Game.Net.Elevation>(item.Node).m_Elevation) * 0.5f;
            }

            Entity objectDefinition = buffer.CreateEntity();
            buffer.AddComponent(objectDefinition, new CreationDefinition
            {
                m_Prefab = item.Prefab,
                m_RandomSeed = item.Plan.Endpoint.GetHashCode(),
                m_Flags = CreationFlags.Attach
            });
            buffer.AddComponent(objectDefinition, new ObjectDefinition
            {
                m_Position = position,
                m_LocalPosition = position,
                m_Rotation = node.m_Rotation,
                m_LocalRotation = node.m_Rotation,
                m_Scale = new float3(1f),
                m_Intensity = 1f,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
                m_ParentMesh = parentMesh,
                m_Elevation = elevation
            });
            buffer.AddComponent(objectDefinition, default(Updated));
            buffer.AddComponent(objectDefinition, default(WorldEngineNodeObjectDefinition));

            Entity nodeDefinition = buffer.CreateEntity();
            buffer.AddComponent(nodeDefinition, new CreationDefinition { m_Original = item.Node });
            buffer.AddComponent(nodeDefinition, default(Updated));
            buffer.AddComponent(nodeDefinition, default(WorldEngineNodeObjectDefinition));
            buffer.AddComponent(nodeDefinition, new NetCourse
            {
                m_Curve = new Bezier4x3(node.m_Position, node.m_Position, node.m_Position, node.m_Position),
                m_Length = 0f,
                m_FixedIndex = -1,
                m_StartPosition = new CoursePos { m_Entity = item.Node, m_Position = node.m_Position, m_Rotation = node.m_Rotation, m_CourseDelta = 0f },
                m_EndPosition = new CoursePos { m_Entity = item.Node, m_Position = node.m_Position, m_Rotation = node.m_Rotation, m_CourseDelta = 1f }
            });
        }

        // ObjectToolSystem.SnapNode: the lowest surface height of the node's compositions.
        private float LowestSurfaceHeight(Entity node)
        {
            float min = float.MaxValue;
            DynamicBuffer<ConnectedEdge> edges = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
            {
                Entity edge = edges[i].m_Edge;
                if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Composition>(edge)) continue;
                Edge e = EntityManager.GetComponentData<Edge>(edge);
                Composition composition = EntityManager.GetComponentData<Composition>(edge);
                Entity end = e.m_Start == node ? composition.m_StartNode : e.m_End == node ? composition.m_EndNode : Entity.Null;
                if (end == Entity.Null || !EntityManager.HasComponent<NetCompositionData>(end)) continue;
                min = math.min(min, EntityManager.GetComponentData<NetCompositionData>(end).m_SurfaceHeight.min);
            }
            return min;
        }

        private void WaitPreview()
        {
            _frames++;
            if (_tempObjects.CalculateEntityCount() == 0)
            {
                if (_frames < PreviewTimeoutFrames) return;
                Discard();
                Split("not placed: the game made no preview of the object");
                return;
            }
            if (++_previewFrames < 2) return;

            // Which preview objects did the game attach to the temporary copy of their node?
            var attachedTo = new HashSet<(Entity Node, Entity Prefab)>();
            using (NativeArray<Entity> objects = _tempObjects.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity o in objects)
                {
                    if (!EntityManager.HasComponent<Attached>(o)) continue;
                    Entity parent = EntityManager.GetComponentData<Attached>(o).m_Parent;
                    Entity original = parent != Entity.Null && EntityManager.HasComponent<Temp>(parent) ? EntityManager.GetComponentData<Temp>(parent).m_Original : parent;
                    if (original != Entity.Null) attachedTo.Add((original, EntityManager.GetComponentData<PrefabRef>(o).m_Prefab));
                }
            }
            var unattached = _batch.Where(b => !attachedTo.Contains((b.Node, b.Prefab))).ToList();
            bool errors = !_tempErrors.IsEmptyIgnoreFilter;
            Import.ImportLog.Write(_kind.Name + "s preview: " + _batch.Count + " emitted, " + (_batch.Count - unattached.Count) + " attached to their node, "
                + (errors ? "errors: " + ErrorReasons() : "no errors"));
            if (!errors && unattached.Count == 0)
            {
                DestroyDefinitions();
                applyMode = ApplyMode.Apply;
                _stage = Stage.WaitApplied;
                _frames = 0;
                return;
            }
            string reason = errors ? "not placed: the game refused it (" + ErrorReasons() + ")" : "not placed: the game did not attach the object to the node";
            Dictionary<Item, string>? refused = errors || unattached.Count > 0 ? RefusedObjects(unattached) : null;
            Discard();
            if (refused == null || refused.Count == 0) { Split(reason); return; }

            // The game said which objects it refused: the others are emitted again at once without
            // them, and each refused one goes to the back of the queue with its next prefab.
            Import.ImportLog.Write(_kind.Name + "s preview: " + refused.Count + " refused, " + (_batch.Count - refused.Count) + " emitted again without them");
            foreach (KeyValuePair<Item, string> pair in refused)
            {
                _batch.Remove(pair.Key);
                Retry(pair.Key, pair.Value, atFront: false);
            }
        }

        // Which batch objects the game refused, each with the reason: an object with an error on
        // something of its own (itself, its node, roads or their temporary copies, their
        // sub-objects) or one not attached to its node. Null when an error belongs to none of
        // them: then the batch is split as before.
        private Dictionary<Item, string>? RefusedObjects(List<Item> unattached)
        {
            var owner = new Dictionary<Entity, Item>();
            foreach (Item item in _batch)
                foreach (Entity e in Neighbourhood(item.Node))
                    owner[e] = item;
            var result = new Dictionary<Item, string>();
            using (NativeArray<Entity> errors = _tempErrors.ToEntityArray(Allocator.Temp))
                foreach (Entity e in errors)
                {
                    Item? item = OwnerOf(e, owner);
                    if (item == null) return null;
                    result[item] = string.Empty;
                }
            var reasons = new Dictionary<Item, SortedSet<string>>();
            using (NativeArray<Entity> icons = _icons.ToEntityArray(Allocator.Temp))
                foreach (Entity icon in icons)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab;
                    if (!EntityManager.HasComponent<ToolErrorData>(prefab)) continue;
                    Item? item = OwnerOf(EntityManager.GetComponentData<Owner>(icon).m_Owner, owner);
                    if (item == null) continue;
                    if (!reasons.TryGetValue(item, out SortedSet<string>? set)) reasons.Add(item, set = new SortedSet<string>(StringComparer.Ordinal));
                    set.Add(Words(EntityManager.GetComponentData<ToolErrorData>(prefab).m_Error.ToString()));
                }
            foreach (Item item in result.Keys.ToList())
                result[item] = "not placed: the game refused it (" + (reasons.TryGetValue(item, out SortedSet<string>? set) ? string.Join(", ", set) : ErrorReasons()) + ")";
            foreach (Item item in unattached)
                if (!result.ContainsKey(item)) result[item] = "not placed: the game did not attach the object to the node";
            return result;
        }

        // The batch object a temporary entity belongs to: through its original, the node it is
        // attached to, its owner and an edge's nodes, a few steps at most.
        private Item? OwnerOf(Entity entity, Dictionary<Entity, Item> owner)
        {
            var seen = new HashSet<Entity>();
            var next = new List<(Entity Entity, int Depth)> { (entity, 0) };
            for (int n = 0; n < next.Count; n++)
            {
                (Entity e, int depth) = next[n];
                if (e == Entity.Null || !seen.Add(e) || !EntityManager.Exists(e)) continue;
                if (owner.TryGetValue(e, out Item? item)) return item;
                if (depth >= 6) continue;
                if (EntityManager.HasComponent<Temp>(e)) next.Add((EntityManager.GetComponentData<Temp>(e).m_Original, depth + 1));
                if (EntityManager.HasComponent<Attached>(e)) next.Add((EntityManager.GetComponentData<Attached>(e).m_Parent, depth + 1));
                if (EntityManager.HasComponent<Owner>(e)) next.Add((EntityManager.GetComponentData<Owner>(e).m_Owner, depth + 1));
                if (EntityManager.HasComponent<Edge>(e))
                {
                    Edge edge = EntityManager.GetComponentData<Edge>(e);
                    next.Add((edge.m_Start, depth + 1));
                    next.Add((edge.m_End, depth + 1));
                }
            }
            return null;
        }

        private void Split(string reason)
        {
            if (_batch.Count > 1)
            {
                _queue.InsertRange(0, _batch);
                foreach (Item item in _batch) _alone.Add(item.Plan);
            }
            else if (_batch.Count == 1 && Retry(_batch[0], reason, atFront: true)) _alone.Add(_batch[0].Plan);
            _batch.Clear();
        }

        // The object's next prefab goes back in the queue (true), or it is not placed when none is left.
        private bool Retry(Item item, string reason, bool atFront)
        {
            string previous = item.PrefabName;
            if (!item.Next(reason.Contains("overlap existing"), _footprintRadius))
            {
                NotPlaced(item.Plan, reason + item.Tried());
                return false;
            }
            Import.ImportLog.Write(_kind.Name + " retry: " + item.Plan.Feature + " with " + item.PrefabName + " after " + previous + " was " + reason.Replace("not placed: ", string.Empty));
            if (atFront) _queue.Insert(0, item); else _queue.Add(item);
            return true;
        }

        private void WaitApplied()
        {
            applyMode = ApplyMode.None;
            _frames++;
            if (_tempNodes.CalculateEntityCount() > 0 && _frames < ApplyTimeoutFrames) return;
            if (_frames < 2) return;
            _stage = Stage.Verify;
            _frames = 0;
        }

        // What the game shows at each node now: the object attached to the node, the node's flags, the ring radius.
        private void Verify()
        {
            if (++_frames < VerifyFrames) return;
            var byParent = new Dictionary<(Entity Node, Entity Prefab), Entity>();
            using (NativeArray<Entity> objects = _builtObjects.ToEntityArray(Allocator.Temp))
                foreach (Entity o in objects)
                    if (EntityManager.HasComponent<Attached>(o))
                        byParent[(EntityManager.GetComponentData<Attached>(o).m_Parent, EntityManager.GetComponentData<PrefabRef>(o).m_Prefab)] = o;
            foreach (Item item in _batch)
            {
                bool attached = byParent.TryGetValue((item.Node, item.Prefab), out Entity placed);
                bool listed = attached && EntityManager.HasBuffer<Game.Objects.SubObject>(item.Node)
                    && Contains(EntityManager.GetBuffer<Game.Objects.SubObject>(item.Node, true), placed);
                string flags = ShownFlags(item.Node);
                string ring = EntityManager.HasComponent<Roundabout>(item.Node)
                    ? EntityManager.GetComponentData<Roundabout>(item.Node).m_Radius.ToString("0.0", CultureInfo.InvariantCulture) + " m" : "none";
                int roads = EntityManager.HasBuffer<ConnectedEdge>(item.Node) ? EntityManager.GetBuffer<ConnectedEdge>(item.Node, true).Length : 0;
                string what = item.Plan.Feature + " with " + item.PrefabName + item.Tried() + " (planned radius " + item.Plan.RadiusMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m"
                    + (item.Plan is PlannedRoundabout r ? ", planned island " + r.IslandRadiusMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m, " + r.Arms + " planned roads" : string.Empty)
                    + (_footprintRadius.TryGetValue(item.PrefabName, out float island) ? ", object island " + island.ToString("0.0", CultureInfo.InvariantCulture) + " m" : string.Empty) + ")";
                if (attached)
                {
                    _applied++;
                    Import.ImportLog.Write(_kind.Name + " applied: " + what + "; object attached to the node" + (listed ? " and listed as its sub-object" : " but not in its sub-object list")
                        + "; " + roads + " roads at the node; node flags " + flags + "; roundabout ring " + ring);
                }
                else
                {
                    string reason = "not placed: the game did not keep the object on the node after applying it";
                    _notApplied[item.Plan] = reason;
                    Import.ImportLog.Write(_kind.Name + " refused: " + what + "; " + reason + "; " + roads + " roads at the node; node flags " + flags + "; roundabout ring " + ring);
                }
            }
            _batch.Clear();
            _stage = Stage.Emit;
        }

        private static bool Contains(DynamicBuffer<Game.Objects.SubObject> buffer, Entity entity)
        {
            for (int i = 0; i < buffer.Length; i++) if (buffer[i].m_SubObject == entity) return true;
            return false;
        }

        private string ShownFlags(Entity node)
        {
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node)) return "unreadable (node gone)";
            CompositionFlags.General flags = 0;
            DynamicBuffer<ConnectedEdge> edges = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
            {
                Entity edge = edges[i].m_Edge;
                if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Composition>(edge)) continue;
                Edge e = EntityManager.GetComponentData<Edge>(edge);
                Composition composition = EntityManager.GetComponentData<Composition>(edge);
                Entity end = e.m_Start == node ? composition.m_StartNode : e.m_End == node ? composition.m_EndNode : Entity.Null;
                if (end == Entity.Null || !EntityManager.HasComponent<NetCompositionData>(end)) continue;
                flags |= EntityManager.GetComponentData<NetCompositionData>(end).m_Flags.m_General;
            }
            return flags.ToString();
        }

        private void Discard()
        {
            DestroyDefinitions();
            applyMode = ApplyMode.Clear;
            _stage = Stage.Emit;
            _settleFrames = 2;
        }

        private void NotPlaced(IPlannedNodeObject plan, string reason)
        {
            _notApplied[plan] = reason;
            Import.ImportLog.Write(_kind.Name + " refused: " + plan.Feature + " at " + plan.Position + "; " + reason);
        }

        private void NotApplyRest(string reason)
        {
            foreach (Item item in _batch.Concat(_queue)) _notApplied[item.Plan] = reason;
            _batch.Clear();
            _queue.Clear();
        }

        private void Finish()
        {
            applyMode = ApplyMode.None;
            _stage = Stage.Idle;
            if (m_ToolSystem != null && m_ToolSystem.activeTool == this)
                m_ToolSystem.activeTool = _previousTool == null || _previousTool == this ? m_DefaultToolSystem : _previousTool;
            _previousTool = null;
            Import.ImportLog.Write(_kind.Name + "s: " + Progress + "; " + _alone.Count + " retried one at a time; not placed: "
                + string.Join("; ", _notApplied.Values.GroupBy(r => r).OrderByDescending(g => g.Count()).Select(g => g.Count() + " " + g.Key)));
            _alone.Clear();
        }

        private void DestroyDefinitions()
        {
            if (_definitions.IsEmptyIgnoreFilter) return;
            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            using (NativeArray<Entity> entities = _definitions.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++) buffer.DestroyEntity(entities[i]);
        }

        // The built node at each planned node, within MatchMetres: for a road end the one with the
        // fewest roads, for a junction the one with the most; then the nearest.
        private Dictionary<IPlannedNodeObject, Entity> FindNodes(IReadOnlyList<IPlannedNodeObject> planned)
        {
            var byCell = new Dictionary<long, List<IPlannedNodeObject>>();
            foreach (IPlannedNodeObject c in planned)
            {
                long key = Cell(new float2((float)c.Position.X, (float)c.Position.Z));
                if (!byCell.TryGetValue(key, out List<IPlannedNodeObject>? list)) byCell.Add(key, list = new List<IPlannedNodeObject>());
                list.Add(c);
            }
            int sign = _kind.DeadEnd ? 1 : -1;
            var best = new Dictionary<IPlannedNodeObject, (Entity Node, int Roads, float Distance)>();
            using (NativeArray<Entity> entities = _nodes.ToEntityArray(Allocator.Temp))
            using (NativeArray<Node> nodes = _nodes.ToComponentDataArray<Node>(Allocator.Temp))
            {
                for (int i = 0; i < nodes.Length; i++)
                {
                    float2 p = nodes[i].m_Position.xz;
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (!byCell.TryGetValue(Cell(p + new float2(dx * CellMetres, dz * CellMetres)), out List<IPlannedNodeObject>? candidates)) continue;
                            foreach (IPlannedNodeObject c in candidates)
                            {
                                float distance = math.distance(p, new float2((float)c.Position.X, (float)c.Position.Z));
                                if (distance > MatchMetres) continue;
                                int roads = EntityManager.GetBuffer<ConnectedEdge>(entities[i], true).Length;
                                if (roads == 0) continue;
                                if (!best.TryGetValue(c, out var current) || sign * roads < sign * current.Roads || (roads == current.Roads && distance < current.Distance))
                                    best[c] = (entities[i], roads, distance);
                            }
                        }
                }
            }
            return best.ToDictionary(p => p.Key, p => p.Value.Node);
        }

        private const float CellMetres = 4f;

        private static long Cell(float2 p) => ((long)math.floor(p.x / CellMetres) << 32) ^ (uint)(int)math.floor(p.y / CellMetres);

        private string ErrorReasons()
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            using (NativeArray<PrefabRef> prefabs = _icons.ToComponentDataArray<PrefabRef>(Allocator.Temp))
                for (int i = 0; i < prefabs.Length; i++)
                    if (EntityManager.HasComponent<ToolErrorData>(prefabs[i].m_Prefab))
                        names.Add(Words(EntityManager.GetComponentData<ToolErrorData>(prefabs[i].m_Prefab).m_Error.ToString()));
            return names.Count == 0 ? "an error without a type" : string.Join(", ", names);
        }

        private static string Words(string name)
        {
            var b = new StringBuilder(name.Length + 8);
            for (int i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsUpper(name[i])) b.Append(' ');
                b.Append(char.ToLowerInvariant(name[i]));
            }
            return b.ToString();
        }

        private static string Format(float3 v) =>
            v.x.ToString("0.#", CultureInfo.InvariantCulture) + " x " + v.y.ToString("0.#", CultureInfo.InvariantCulture) + " x " + v.z.ToString("0.#", CultureInfo.InvariantCulture) + " m";

        private sealed class Item
        {
            private readonly Dictionary<string, Entity> _prefabs;

            public Item(IPlannedNodeObject plan, Entity node, IReadOnlyList<string> candidates, Dictionary<string, Entity> prefabs)
            {
                Plan = plan; Node = node; Candidates = candidates; _prefabs = prefabs;
            }
            public IPlannedNodeObject Plan { get; }
            public Entity Node { get; }

            /// <summary>The prefabs to try, best first; <see cref="Index"/> is the one tried now.</summary>
            public IReadOnlyList<string> Candidates { get; }
            public int Index { get; private set; }
            public string PrefabName => Candidates[Index];
            public Entity Prefab => _prefabs[PrefabName];

            private readonly List<string> _tried = new List<string>();

            /// <summary>
            /// Moves to the next prefab worth trying (after an overlap, none with a bigger island);
            /// false when none is left.
            /// </summary>
            public bool Next(bool overlapped, IReadOnlyDictionary<string, float> islandRadius)
            {
                _tried.Add(PrefabName);
                int next = NodeObjectRetry.NextCandidate(Candidates, Index, overlapped, islandRadius);
                if (next < 0) return false;
                Index = next;
                return true;
            }

            /// <summary>" (tried A, B)" once more than one prefab was tried or skipped, else empty.</summary>
            public string Tried()
            {
                var tried = _tried.Contains(PrefabName) ? _tried : _tried.Append(PrefabName).ToList();
                return tried.Count == 1 && Candidates.Count == 1 ? string.Empty
                    : " (tried " + string.Join(", ", tried) + (Candidates.Count > tried.Count ? "; not tried " + string.Join(", ", Candidates.Except(tried)) : string.Empty) + ")";
            }
        }
    }
}
