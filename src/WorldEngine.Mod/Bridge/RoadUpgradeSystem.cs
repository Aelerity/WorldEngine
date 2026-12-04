using System;
using System.Collections.Generic;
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
using WorldEngine.Core.Roads;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>Marks the upgrade definitions this system emitted, so it destroys only its own.</summary>
    public struct WorldEngineRoadUpgradeDefinition : IComponentData
    {
    }

    /// <summary>
    /// Puts the planned road upgrades (bike lanes, wide sidewalks, grass, street trees, medians,
    /// lighting) on the built road edges once every network pass is done. Everything set is the
    /// vanilla game's own data: the edge's <see cref="Upgraded"/> composition flags, what its
    /// road-upgrade tool sets, so the map loads the same without WorldEngine.
    /// </summary>
    /// <remarks>
    /// <para>An upgrade is emitted the way <see cref="TrafficControlSystem"/> emits a turn ban, the
    /// shape the vanilla tool emits for an edge upgrade (NetToolSystem.CreateUpgrade, 1.6.4f1):
    /// original = edge, its prefab, Align | SubElevation | Upgrade | Parent, the edge's Upgraded,
    /// its SubReplacement buffer, and a course along the whole edge. The new flags are OR'ed into
    /// the edge's current Upgraded, so turn bans, tram tracks and earlier upgrades stay: nothing is
    /// cleared. Sides are geometric (m_Left / m_Right of the edge's curve direction).</para>
    /// <para>Only flags the edge's road prefab takes are emitted (NetData.m_SideFlagMask and
    /// m_GeneralFlagMask, the vanilla tool's own test); the rest are reported as not held. Lighting
    /// on a type that takes none is dropped silently: that road type brings its own lights.</para>
    /// <para>Edges in one batch share no node. A batch whose preview shows an error is split; a
    /// single edge in error is not upgraded. After each apply the edge compositions are read back
    /// and one line per edge logs the flags asked for and the flags the game holds.</para>
    /// </remarks>
    public sealed partial class RoadUpgradeSystem : ToolBaseSystem
    {
        private const int BatchSize = 64;
        private const int PreviewTimeoutFrames = 120;
        private const int ApplyTimeoutFrames = 300;
        private const int VerifyFrames = 3;

        private enum Stage { Idle, Emit, WaitPreview, WaitApplied, Verify }

        private sealed class Item
        {
            public Item(Entity edge, EdgeRoadUpgrade upgrade, CompositionFlags asked, string dropped)
            {
                Edge = edge; Upgrade = upgrade; Asked = asked; Dropped = dropped;
            }
            public Entity Edge { get; }
            public EdgeRoadUpgrade Upgrade { get; }
            public CompositionFlags Asked { get; }
            // The reason flags were left out because the road type takes none, or empty.
            public string Dropped { get; }
        }

        private ToolOutputBarrier _barrier = null!;
        private EntityQuery _definitions;
        private EntityQuery _edges;
        private EntityQuery _tempEdges;
        private EntityQuery _tempErrors;
        private EntityQuery _icons;
        private PlacementErrorSwitch _errors = null!;
        private PlacementErrorSwitch _shapeErrors = null!;
        private PlacementErrorSwitch _clearanceErrors = null!;
        private ToolBaseSystem? _previousTool;

        private Stage _stage = Stage.Idle;
        private readonly List<Item> _queue = new List<Item>();
        private readonly List<Item> _batch = new List<Item>();
        private readonly HashSet<Item> _alone = new HashSet<Item>();
        private readonly Dictionary<PlannedRoadUpgrade, string> _notHeld = new Dictionary<PlannedRoadUpgrade, string>();
        private int _total;
        private int _held;
        private int _frames;
        private int _previewFrames;
        private int _settleFrames;
        private bool _stopRequested;

        public override string toolID => "WorldEngine.RoadUpgrades";

        public bool IsBusy => _stage != Stage.Idle;

        /// <summary>Planned pieces that do not hold every upgrade asked for, with the reason.</summary>
        public IReadOnlyDictionary<PlannedRoadUpgrade, string> NotHeld => _notHeld;

        /// <summary>Edges that hold every upgrade asked for.</summary>
        public int Held => _held;

        public string Progress => "Road upgrades: " + _held + " of " + _total + " road edges upgraded" + (_notHeld.Count > 0 ? ", " + _notHeld.Count + " pieces not fully held" : string.Empty);

        protected override void OnCreate()
        {
            base.OnCreate();
            _barrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            _definitions = GetEntityQuery(ComponentType.ReadOnly<WorldEngineRoadUpgradeDefinition>());
            _edges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<Road>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            _tempEdges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            _tempErrors = GetEntityQuery(ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Temp>());
            _icons = GetEntityQuery(ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>());
            EntityQuery errorPrefabs = GetEntityQuery(PlacementErrorSwitch.Query);
            _errors = new PlacementErrorSwitch(EntityManager, errorPrefabs, PlacementErrorSwitch.RoadErrors);
            _shapeErrors = new PlacementErrorSwitch(EntityManager, errorPrefabs, PlacementErrorSwitch.ShapeErrors);
            _clearanceErrors = new PlacementErrorSwitch(EntityManager, errorPrefabs, PlacementErrorSwitch.ClearanceErrors);
        }

        protected override void OnDestroy()
        {
            try { Abandon("the game shut World Engine down"); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not restore the placement errors and the active tool after road upgrades: " + ex); }
            base.OnDestroy();
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Abandon("the map was unloaded");
        }

        /// <summary>Starts upgrading the built edges of the plan's pieces; main thread only.</summary>
        public void Begin(RoadUpgradesPlan plan, RoadsPlan? roads)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (_stage != Stage.Idle) throw new InvalidOperationException("Road upgrades are already being applied.");
            _queue.Clear(); _batch.Clear(); _alone.Clear(); _notHeld.Clear();
            _held = 0; _frames = 0; _settleFrames = 0; _stopRequested = false;
            var found = new HashSet<PlannedRoadUpgrade>();
            using (NativeArray<Entity> entities = _edges.ToEntityArray(Allocator.Temp))
            using (NativeArray<Curve> curves = _edges.ToComponentDataArray<Curve>(Allocator.Temp))
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    EdgeRoadUpgrade? upgrade = plan.ForEdge(Polyline(curves[i].m_Bezier, curves[i].m_Length));
                    if (upgrade == null) continue;
                    found.Add(upgrade.Planned);
                    Item? item = Prepare(entities[i], upgrade);
                    if (item != null) _queue.Add(item);
                }
            }
            foreach (PlannedRoadUpgrade piece in plan.Pieces)
                if (!found.Contains(piece)) _notHeld[piece] = "no built road edge lies along the piece (the game split, merged or refused it)";
            _total = _queue.Count;
            Import.ImportLog.Write("road upgrades start: " + plan.Pieces.Count + " pieces planned, " + _total + " road edges to upgrade, " + _notHeld.Count + " pieces not found or refused");
            if (_queue.Count == 0) return;
            _errors.SwitchOff();
            if (roads == null || roads.ForceInvalidShape) _shapeErrors.SwitchOff();
            if (roads == null || roads.ForceNotEnoughClearance) _clearanceErrors.SwitchOff();
            _previousTool = m_ToolSystem.activeTool;
            m_ToolSystem.activeTool = this;
            applyMode = ApplyMode.None;
            _stage = Stage.Emit;
        }

        // The flags the edge's road type takes; null (and the reason in NotHeld) when it takes none of them.
        private Item? Prepare(Entity edge, EdgeRoadUpgrade upgrade)
        {
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
            RoadUpgrades accepted = EntityManager.HasComponent<NetData>(prefab) ? RoadUpgradeFlags.Accepted(EntityManager.GetComponentData<NetData>(prefab)) : RoadUpgrades.None;
            RoadUpgrades asked = upgrade.Left | upgrade.Right | upgrade.Whole;
            // A road type without lighting brings its own street lights.
            RoadUpgrades refused = asked & ~accepted & ~RoadUpgrades.Lighting;
            string dropped = refused == RoadUpgrades.None ? string.Empty
                : "the road type " + PrefabName(prefab) + " takes no " + RoadUpgradeKinds.Names(refused);
            var flags = new CompositionFlags
            {
                m_Left = RoadUpgradeFlags.Side(upgrade.Left & accepted),
                m_Right = RoadUpgradeFlags.Side(upgrade.Right & accepted),
                m_General = RoadUpgradeFlags.General(upgrade.Whole & accepted)
            };
            if (dropped.Length > 0) NotHold(upgrade.Planned, dropped);
            if (flags.m_Left == 0 && flags.m_Right == 0 && flags.m_General == 0) return null;
            return new Item(edge, upgrade, flags, dropped);
        }

        private string PrefabName(Entity prefab)
        {
            try
            {
                PrefabSystem prefabs = World.GetExistingSystemManaged<PrefabSystem>();
                if (prefabs != null && prefabs.TryGetPrefab(prefab, out PrefabBase p) && p != null) return p.name;
            }
            catch (Exception) { }
            return "of the road";
        }

        /// <summary>Stops between batches; the edges not yet upgraded are reported as not held.</summary>
        public void RequestStop() => _stopRequested = true;

        /// <summary>Stops at once and puts the placement errors and the active tool back.</summary>
        public void Abandon(string reason)
        {
            if (_stage == Stage.Idle) { _clearanceErrors?.Restore(); _shapeErrors?.Restore(); _errors?.Restore(); return; }
            try { DestroyDefinitions(); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not remove its road upgrade definitions: " + ex); }
            NotHoldRest("not applied: " + reason);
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
                Mod.Log.Error("WorldEngine road upgrades failed: " + ex);
                NotHoldRest("not applied: " + ex.Message);
                try { Discard(); }
                catch (Exception clear)
                {
                    Mod.Log.Error("WorldEngine could not clear the road upgrade preview: " + clear);
                    Finish();
                }
            }
            return inputDeps;
        }

        private void Emit()
        {
            if (_settleFrames > 0) { _settleFrames--; return; }
            applyMode = ApplyMode.None;
            if (_batch.Count == 0 && _stopRequested) { NotHoldRest("not applied: the Import was cancelled first"); Finish(); return; }
            if (_batch.Count == 0) TakeBatch();
            if (_batch.Count == 0) { Finish(); return; }
            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            for (int i = _batch.Count - 1; i >= 0; i--)
            {
                Item item = _batch[i];
                if (!EntityManager.Exists(item.Edge) || !EntityManager.HasComponent<Edge>(item.Edge) || EntityManager.HasComponent<Deleted>(item.Edge))
                {
                    NotHold(item.Upgrade.Planned, "not applied: the road edge was replaced after the roads were built");
                    _batch.RemoveAt(i);
                    continue;
                }
                EmitEdgeUpgrade(buffer, item.Edge, item.Asked);
            }
            if (_batch.Count == 0) return;
            _stage = Stage.WaitPreview;
            _frames = 0; _previewFrames = 0;
        }

        // Up to BatchSize edges in queue order that share no node.
        private void TakeBatch()
        {
            var used = new HashSet<Entity>();
            for (int i = 0; i < _queue.Count && _batch.Count < BatchSize; i++)
            {
                bool alone = _alone.Contains(_queue[i]);
                if (alone && _batch.Count > 0) continue;
                Entity edge = _queue[i].Edge;
                var near = new List<Entity> { edge };
                if (EntityManager.Exists(edge) && EntityManager.HasComponent<Edge>(edge))
                {
                    Edge e = EntityManager.GetComponentData<Edge>(edge);
                    near.Add(e.m_Start); near.Add(e.m_End);
                }
                if (near.Any(used.Contains)) continue;
                used.UnionWith(near);
                _batch.Add(_queue[i]);
                _queue.RemoveAt(i--);
                if (alone) break;
            }
        }

        // NetToolSystem.CreateUpgrade for an edge, as TrafficControlSystem emits a turn ban: the
        // edge's current Upgraded with the new flags OR'ed in, never cleared.
        private void EmitEdgeUpgrade(EntityCommandBuffer buffer, Entity edge, CompositionFlags add)
        {
            Upgraded upgraded = EntityManager.HasComponent<Upgraded>(edge) ? EntityManager.GetComponentData<Upgraded>(edge) : default;
            upgraded.m_Flags.m_General |= add.m_General;
            upgraded.m_Flags.m_Left |= add.m_Left;
            upgraded.m_Flags.m_Right |= add.m_Right;
            Entity definition = buffer.CreateEntity();
            buffer.AddComponent(definition, new CreationDefinition
            {
                m_Original = edge,
                m_Prefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab,
                m_Flags = CreationFlags.Align | CreationFlags.SubElevation | CreationFlags.Upgrade | CreationFlags.Parent
            });
            buffer.AddComponent(definition, upgraded);
            DynamicBuffer<SubReplacement> replacements = buffer.AddBuffer<SubReplacement>(definition);
            if (EntityManager.HasBuffer<SubReplacement>(edge))
            {
                DynamicBuffer<SubReplacement> existing = EntityManager.GetBuffer<SubReplacement>(edge, true);
                for (int i = 0; i < existing.Length; i++) replacements.Add(existing[i]);
            }
            buffer.AddComponent(definition, default(Updated));
            buffer.AddComponent(definition, default(WorldEngineRoadUpgradeDefinition));
            Edge e = EntityManager.GetComponentData<Edge>(edge);
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
            var course = new NetCourse
            {
                m_Curve = curve,
                m_Length = MathUtils.Length(curve),
                m_FixedIndex = EntityManager.HasComponent<Fixed>(edge) ? EntityManager.GetComponentData<Fixed>(edge).m_Index : -1
            };
            course.m_StartPosition.m_Entity = e.m_Start;
            course.m_StartPosition.m_Position = curve.a;
            course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(curve));
            course.m_StartPosition.m_CourseDelta = 0f;
            course.m_StartPosition.m_Flags = CoursePosFlags.IsFirst;
            course.m_EndPosition.m_Entity = e.m_End;
            course.m_EndPosition.m_Position = curve.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(curve));
            course.m_EndPosition.m_CourseDelta = 1f;
            course.m_EndPosition.m_Flags = CoursePosFlags.IsLast;
            buffer.AddComponent(definition, course);
        }

        private void WaitPreview()
        {
            _frames++;
            if (_tempEdges.CalculateEntityCount() == 0)
            {
                if (_frames < PreviewTimeoutFrames) return;
                Discard();
                Split("not applied: the game made no change to the road");
                return;
            }
            if (++_previewFrames < 2) return;
            if (_tempErrors.IsEmptyIgnoreFilter)
            {
                DestroyDefinitions();
                applyMode = ApplyMode.Apply;
                _stage = Stage.WaitApplied;
                _frames = 0;
                return;
            }
            string reasons = ErrorReasons();
            Discard();
            Split("not applied: the game refused the upgrade (" + reasons + ")");
        }

        private void Split(string reason)
        {
            if (_batch.Count > 1)
            {
                _queue.InsertRange(0, _batch);
                foreach (Item item in _batch) _alone.Add(item);
            }
            else if (_batch.Count == 1) NotHold(_batch[0].Upgrade.Planned, reason);
            _batch.Clear();
        }

        private void WaitApplied()
        {
            applyMode = ApplyMode.None;
            _frames++;
            if (_tempEdges.CalculateEntityCount() > 0 && _frames < ApplyTimeoutFrames) return;
            if (_frames < 2) return;
            _stage = Stage.Verify;
            _frames = 0;
        }

        // What each edge of the batch holds now: its Upgraded and its edge composition's flags
        // (the game drops beautification on elevated and tunnel edges: CompositionSelectSystem).
        // One log line per edge: the flags asked for and the flags the game holds.
        private void Verify()
        {
            if (++_frames < VerifyFrames) return;
            foreach (Item item in _batch)
            {
                CompositionFlags upgraded = default, shown = default;
                string? failure = null;
                if (!EntityManager.Exists(item.Edge) || !EntityManager.HasComponent<Edge>(item.Edge) || EntityManager.HasComponent<Deleted>(item.Edge))
                    failure = "not applied: the game replaced the road edge";
                else
                {
                    if (EntityManager.HasComponent<Upgraded>(item.Edge)) upgraded = EntityManager.GetComponentData<Upgraded>(item.Edge).m_Flags;
                    Composition composition = EntityManager.HasComponent<Composition>(item.Edge) ? EntityManager.GetComponentData<Composition>(item.Edge) : default;
                    if (composition.m_Edge != Entity.Null && EntityManager.HasComponent<NetCompositionData>(composition.m_Edge))
                        shown = EntityManager.GetComponentData<NetCompositionData>(composition.m_Edge).m_Flags;
                    RoadUpgrades missing = Missing(item.Asked, shown);
                    if (missing != RoadUpgrades.None)
                        failure = "the game does not hold " + RoadUpgradeKinds.Names(missing) + " on the road (its composition has none)";
                }
                Import.ImportLog.Write("road upgrade " + item.Upgrade.Planned.Piece.PieceId + " (" + item.Upgrade.Planned.Piece.Feature + "): asked " + Describe(item.Asked)
                    + "; edge upgraded " + Describe(upgraded) + "; composition shows " + Describe(shown)
                    + (item.Dropped.Length > 0 ? "; " + item.Dropped : string.Empty) + (failure == null ? "; held" : "; " + failure));
                if (failure == null) _held++;
                else NotHold(item.Upgrade.Planned, failure);
            }
            _batch.Clear();
            _stage = Stage.Emit;
        }

        private static RoadUpgrades Missing(CompositionFlags asked, CompositionFlags shown) =>
            RoadUpgradeFlags.FromSide(asked.m_Left & ~shown.m_Left) | RoadUpgradeFlags.FromSide(asked.m_Right & ~shown.m_Right)
            | RoadUpgradeFlags.FromGeneral(asked.m_General & ~shown.m_General);

        // The upgrade part of composition flags: "left bikeLane+trees, right ..., general ...".
        private static string Describe(CompositionFlags f) =>
            "left " + Tokens(RoadUpgradeFlags.FromSide(f.m_Left)) + ", right " + Tokens(RoadUpgradeFlags.FromSide(f.m_Right)) + ", general " + Tokens(RoadUpgradeFlags.FromGeneral(f.m_General));

        private static string Tokens(RoadUpgrades u) => u == RoadUpgrades.None ? "none" : string.Join("+", RoadUpgradeKinds.Each(u).Select(RoadUpgradeKinds.Token));

        private void NotHold(PlannedRoadUpgrade piece, string reason)
        {
            if (_notHeld.TryGetValue(piece, out string? current))
            {
                if (!current.Contains(reason)) _notHeld[piece] = current + "; " + reason;
            }
            else _notHeld[piece] = reason;
        }

        private void Discard()
        {
            DestroyDefinitions();
            applyMode = ApplyMode.Clear;
            _stage = Stage.Emit;
            _settleFrames = 2;
        }

        private void NotHoldRest(string reason)
        {
            foreach (Item item in _batch.Concat(_queue)) NotHold(item.Upgrade.Planned, reason);
            _batch.Clear();
            _queue.Clear();
        }

        private void Finish()
        {
            applyMode = ApplyMode.None;
            _stage = Stage.Idle;
            _clearanceErrors.Restore();
            _shapeErrors.Restore();
            _errors.Restore();
            if (m_ToolSystem != null && m_ToolSystem.activeTool == this)
                m_ToolSystem.activeTool = _previousTool == null || _previousTool == this ? m_DefaultToolSystem : _previousTool;
            _previousTool = null;
            Import.ImportLog.Write("road upgrades: " + Progress + "; " + _alone.Count + " retried one at a time");
            _alone.Clear();
        }

        private void DestroyDefinitions()
        {
            if (_definitions.IsEmptyIgnoreFilter) return;
            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            using (NativeArray<Entity> entities = _definitions.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++) buffer.DestroyEntity(entities[i]);
        }

        // The built edge as a polyline, a point about every 4 m (as RoadNamingSystem matches edges).
        private static RoadPoint[] Polyline(Bezier4x3 curve, float length)
        {
            int count = math.clamp((int)math.ceil(length / 4f), 4, 128);
            var points = new RoadPoint[count + 1];
            for (int k = 0; k <= count; k++)
            {
                float3 p = MathUtils.Position(curve, k / (float)count);
                points[k] = new RoadPoint(p.x, p.z);
            }
            return points;
        }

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
    }
}
