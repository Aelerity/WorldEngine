using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Colossal.Mathematics;
using Game.City;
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

namespace WorldEngine.Mod.Bridge
{
    /// <summary>Marks the upgrade definitions this system emitted, so it destroys only its own.</summary>
    public struct WorldEngineTrafficControlDefinition : IComponentData
    {
    }

    /// <summary>
    /// Sets the planned control (traffic lights, all-way stop, no lights) on the built junction
    /// nodes, then the planned turn bans on the ends of the roads approaching them, after every road
    /// pass. Everything set is the vanilla game's own data (node and edge <see cref="Upgraded"/>
    /// flags, what its road-upgrade tool sets), so the map behaves the same without WorldEngine.
    /// </summary>
    /// <remarks>
    /// <para>A junction control is an upgrade of its node, the shape the vanilla net tool emits for
    /// a node upgrade (NetToolSystem.CreateUpgrade for a control point, verified in 1.6.4f1): a
    /// creation definition whose original is the node, with the node's prefab, the flags Align,
    /// SubElevation, Upgrade and Parent, an <see cref="Upgraded"/> with the new composition flags,
    /// and a course that starts and ends on the node. Why a pass of its own: the game's
    /// GenerateNodesSystem drops Upgraded and the Upgrade flag from a course with two different
    /// ends, so the flags cannot ride on the roads. ApplyNetSystem copies the temporary node's
    /// Upgraded onto the original node, and CompositionSelectSystem then lights the junction
    /// (General.TrafficLights), gives it an all-way stop (General.AllWayStop) or keeps lights off
    /// (General.RemoveTrafficLights).</para>
    /// <para>A turn ban is an upgrade of the approaching edge, the shape the vanilla tool emits for
    /// an edge upgrade (NetToolSystem.CreateUpgrade for an edge, 1.6.4f1): original = edge, its
    /// prefab, Align | SubElevation | Upgrade | Parent, the edge's Upgraded with the side flags
    /// ForbidLeftTurn / ForbidRightTurn / ForbidStraight added, its SubReplacement buffer, and a
    /// course along the whole edge from its start node to its end node. The side is the one whose
    /// lanes arrive at the junction, as the tool sets it (NetToolSystem.AddControlPoints): at the
    /// edge's end node m_Right in right-hand traffic (m_Left in left-hand), at its start node
    /// m_Left (m_Right). LaneSystem reads the flags from the node composition of that edge end
    /// and marks the banned node lanes forbidden; CompositionSelectSystem drops them at a node it
    /// does not treat as an intersection.</para>
    /// <para>Crosswalks (ticket #80) ride on the same edge upgrade: the vanilla crosswalk upgrade's
    /// side flags AddCrosswalk / RemoveCrosswalk on that end's side (CompositionSelectSystem.GetNodeFlags
    /// removes the node composition's General.Crosswalk at an intersection end with RemoveCrosswalk,
    /// and adds it with AddCrosswalk, also at a node between two roads). A flag is emitted only where
    /// the node composition shows something else than wanted; each end is read back.</para>
    /// <para>Junctions are found by position: the built node within <see cref="MatchMetres"/> of
    /// the planned junction with the most roads. Junctions upgraded in one batch share no road and
    /// no neighbouring node, so their previews never touch. After each apply the node compositions
    /// are read back and one line per junction logs the flags asked for and the flags the game
    /// holds: a junction that does not show them is not applied.</para>
    /// <para>The placement errors the roads were forced past stay off for the preview (the
    /// upgrade regenerates the roads meeting at the node). A batch whose preview still shows an
    /// error is split; a single junction in error is not applied.</para>
    /// </remarks>
    public sealed partial class TrafficControlSystem : ToolBaseSystem
    {
        private const int BatchSize = 32;
        private int _batchSize = BatchSize;
        private const int PreviewTimeoutFrames = 120;
        private const int ApplyTimeoutFrames = 300;

        /// <summary>A built node this close (metres, horizontally) to a planned junction is that junction.</summary>
        public const float MatchMetres = 2f;

        // The built road leaving the junction must point this close (cosine) to the planned approach.
        private const float ApproachCosine = 0.8f;

        private const CompositionFlags.General ControlFlags =
            CompositionFlags.General.TrafficLights | CompositionFlags.General.RemoveTrafficLights | CompositionFlags.General.AllWayStop;

        private const CompositionFlags.Side TurnFlags =
            CompositionFlags.Side.ForbidLeftTurn | CompositionFlags.Side.ForbidRightTurn | CompositionFlags.Side.ForbidStraight;

        private enum Stage { Idle, Emit, WaitPreview, WaitApplied, Verify }

        // Frames after the apply before the junctions are checked: the game selects the new compositions meanwhile.
        private const int VerifyFrames = 3;

        private const CompositionFlags.Side CrosswalkFlags = CompositionFlags.Side.AddCrosswalk | CompositionFlags.Side.RemoveCrosswalk;

        // One junction's work: its control, or the turn bans and crosswalks on the ends of the roads meeting there.
        private sealed class Item
        {
            public Item(PlannedJunctionControl control, Entity node) { Control = control; Node = node; }
            public Item(IEnumerable<PlannedTurnBan> bans, IEnumerable<PlannedCrosswalk> crosswalks, Entity node) { Bans = bans.ToArray(); Crosswalks = crosswalks.ToArray(); Node = node; }
            public PlannedJunctionControl? Control { get; }
            public PlannedTurnBan[] Bans { get; } = Array.Empty<PlannedTurnBan>();
            public PlannedCrosswalk[] Crosswalks { get; } = Array.Empty<PlannedCrosswalk>();
            public Entity Node { get; }
            // Filled when emitted: each ban's built edge, whether the node is its end, and the side flags asked for.
            public List<(PlannedTurnBan Ban, Entity Edge, bool AtEnd, CompositionFlags.Side Flags)> Edges { get; } = new List<(PlannedTurnBan, Entity, bool, CompositionFlags.Side)>();
            // Filled when emitted: each crosswalk's built edge, whether the node is its end, and the side flag asked for (0: the game already shows what is wanted).
            public List<(PlannedCrosswalk Crosswalk, Entity Edge, bool AtEnd, CompositionFlags.Side Flags)> CrosswalkEdges { get; } = new List<(PlannedCrosswalk, Entity, bool, CompositionFlags.Side)>();
            public string Name => Control != null ? Control.Feature : "road ends at " + (Bans.Length != 0 ? Bans[0].Endpoint : Crosswalks[0].Endpoint);
        }

        private ToolOutputBarrier _barrier = null!;
        private CityConfigurationSystem _city = null!;
        private EntityQuery _definitions;
        private EntityQuery _nodes;
        private EntityQuery _tempNodes;
        private EntityQuery _tempErrors;
        private EntityQuery _icons;
        private PlacementErrorSwitch _errors = null!;
        private PlacementErrorSwitch _shapeErrors = null!;
        private PlacementErrorSwitch _clearanceErrors = null!;
        private ToolBaseSystem? _previousTool;

        private Stage _stage = Stage.Idle;
        private readonly List<Item> _queue = new List<Item>();
        private readonly List<Item> _batch = new List<Item>();
        private readonly Dictionary<PlannedJunctionControl, string> _notApplied = new Dictionary<PlannedJunctionControl, string>();
        private readonly Dictionary<PlannedTurnBan, string> _bansNotApplied = new Dictionary<PlannedTurnBan, string>();
        private readonly Dictionary<PlannedCrosswalk, string> _crosswalksNotApplied = new Dictionary<PlannedCrosswalk, string>();
        private readonly HashSet<Item> _alone = new HashSet<Item>();
        private int _total;
        private int _totalBans;
        private int _totalCrosswalks;
        private int _applied;
        private int _bansApplied;
        private int _crosswalksApplied;
        private int _frames;
        private int _previewFrames;
        private int _settleFrames;
        private bool _stopRequested;

        public override string toolID => "WorldEngine.TrafficControl";

        public bool IsBusy => _stage != Stage.Idle;

        /// <summary>Junctions whose control could not be set, with the reason.</summary>
        public IReadOnlyDictionary<PlannedJunctionControl, string> NotApplied => _notApplied;

        /// <summary>Turn bans that could not be set, with the reason.</summary>
        public IReadOnlyDictionary<PlannedTurnBan, string> BansNotApplied => _bansNotApplied;

        public int Applied => _applied;

        public int BansApplied => _bansApplied;

        /// <summary>Crosswalks (kept, removed, added per road end) that could not be set, with the reason.</summary>
        public IReadOnlyDictionary<PlannedCrosswalk, string> CrosswalksNotApplied => _crosswalksNotApplied;

        public int CrosswalksApplied => _crosswalksApplied;

        public string Progress => "Traffic control: " + _applied + " of " + _total + " junctions set" + (_notApplied.Count > 0 ? ", " + _notApplied.Count + " not applied" : string.Empty)
            + (_totalBans > 0 ? "; " + _bansApplied + " of " + _totalBans + " turn bans set" + (_bansNotApplied.Count > 0 ? ", " + _bansNotApplied.Count + " not applied" : string.Empty) : string.Empty)
            + (_totalCrosswalks > 0 ? "; " + _crosswalksApplied + " of " + _totalCrosswalks + " crosswalks as mapped" + (_crosswalksNotApplied.Count > 0 ? ", " + _crosswalksNotApplied.Count + " not applied" : string.Empty) : string.Empty);

        protected override void OnCreate()
        {
            base.OnCreate();
            _barrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            _city = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            _definitions = GetEntityQuery(ComponentType.ReadOnly<WorldEngineTrafficControlDefinition>());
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
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not restore the placement errors and the active tool after traffic control: " + ex); }
            base.OnDestroy();
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Abandon("the map was unloaded");
        }

        /// <summary>
        /// Starts setting the plan's junction controls and turn bans; main thread only. The placement
        /// errors the roads were forced past (<paramref name="roads"/>) stay off for the previews.
        /// </summary>
        public void Begin(TrafficControlPlan plan, RoadsPlan? roads)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (_stage != Stage.Idle) throw new InvalidOperationException("Traffic control is already being applied.");
            _batchSize = RoadCullPatch.IsActive() ? 64 : BatchSize;
            _queue.Clear(); _batch.Clear(); _notApplied.Clear(); _bansNotApplied.Clear(); _crosswalksNotApplied.Clear(); _alone.Clear();
            _applied = 0; _bansApplied = 0; _crosswalksApplied = 0; _frames = 0; _settleFrames = 0; _stopRequested = false;
            _total = plan.Junctions.Count;
            _totalBans = plan.TurnBans.Count;
            _totalCrosswalks = plan.Crosswalks.Approaches.Count;
            // Turn bans and crosswalks on the road ends at one node go together: one edge upgrade per road.
            var ends = plan.TurnBans.Select(b => (b.Endpoint, b.Position, (object)b)).Concat(plan.Crosswalks.Approaches.Select(c => (c.Endpoint, c.Position, (object)c)))
                .GroupBy(e => e.Endpoint, StringComparer.Ordinal).Select(g => ((object)g.Select(e => e.Item3).ToArray(), g.First().Position));
            var wanted = plan.Junctions.Select(j => ((object)j, j.Position)).Concat(ends).ToList();
            Dictionary<object, Entity> found = FindNodes(wanted);
            foreach ((object key, RoadPoint _) in wanted)
            {
                // A crosswalk between junctions sits on a node where two roads meet; everything else needs a junction.
                int needed = key is object[] e && e.All(x => x is PlannedCrosswalk c && c.MidBlock) ? 2 : 3;
                string missing = !found.TryGetValue(key, out Entity node)
                    ? "not applied: no road node was found there after the roads were built (the game refused or moved the roads meeting there)"
                    : RoadsAt(node) < needed
                        ? "not applied: the game built no " + (needed == 2 ? "road node" : "junction") + " there (" + RoadsAt(node) + " roads meet at the node)"
                        : string.Empty;
                if (key is PlannedJunctionControl j)
                {
                    if (missing.Length != 0) _notApplied[j] = missing;
                    else _queue.Add(new Item(j, node));
                }
                else
                {
                    var items = (object[])key;
                    PlannedTurnBan[] bans = items.OfType<PlannedTurnBan>().ToArray();
                    PlannedCrosswalk[] crosswalks = items.OfType<PlannedCrosswalk>().ToArray();
                    if (missing.Length == 0) { _queue.Add(new Item(bans, crosswalks, node)); continue; }
                    foreach (PlannedTurnBan b in bans) _bansNotApplied[b] = missing;
                    foreach (PlannedCrosswalk c in crosswalks) _crosswalksNotApplied[c] = missing;
                }
            }
            Import.ImportLog.Write("traffic control start: " + _total + " junctions, " + _totalBans + " turn bans and " + _totalCrosswalks + " crosswalks planned, " + _queue.Count + " nodes found in the game, "
                + _notApplied.Count + " controls, " + _bansNotApplied.Count + " turn bans and " + _crosswalksNotApplied.Count + " crosswalks not found; " + (_city.leftHandTraffic ? "left" : "right") + "-hand traffic");
            if (_queue.Count == 0) return;
            _errors.SwitchOff();
            if (roads == null || roads.ForceInvalidShape) _shapeErrors.SwitchOff();
            if (roads == null || roads.ForceNotEnoughClearance) _clearanceErrors.SwitchOff();
            _previousTool = m_ToolSystem.activeTool;
            m_ToolSystem.activeTool = this;
            applyMode = ApplyMode.None;
            _stage = Stage.Emit;
        }

        /// <summary>Stops between batches; the junctions not yet set are reported as not applied.</summary>
        public void RequestStop() => _stopRequested = true;

        /// <summary>Stops at once and puts the placement errors and the active tool back.</summary>
        public void Abandon(string reason)
        {
            if (_stage == Stage.Idle) { _clearanceErrors?.Restore(); _shapeErrors?.Restore(); _errors?.Restore(); return; }
            try { DestroyDefinitions(); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not remove its traffic control definitions: " + ex); }
            NotApplyRest("not applied: " + reason);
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
                Mod.Log.Error("WorldEngine traffic control failed: " + ex);
                NotApplyRest("not applied: " + ex.Message);
                try { Discard(); }
                catch (Exception clear)
                {
                    Mod.Log.Error("WorldEngine could not clear the traffic control preview: " + clear);
                    Finish();
                }
            }
            return inputDeps;
        }

        private void Emit()
        {
            if (_settleFrames > 0) { _settleFrames--; return; }
            applyMode = ApplyMode.None;
            if (_batch.Count == 0 && _stopRequested) { NotApplyRest("not applied: the Import was cancelled first"); Finish(); return; }
            if (_batch.Count == 0) TakeBatch();
            if (_batch.Count == 0) { Finish(); return; }

            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            for (int i = _batch.Count - 1; i >= 0; i--)
            {
                Item item = _batch[i];
                if (!EntityManager.Exists(item.Node) || !EntityManager.HasComponent<Node>(item.Node) || EntityManager.HasComponent<Deleted>(item.Node))
                {
                    NotApply(item, "not applied: the junction's node was replaced after the roads were built");
                    _batch.RemoveAt(i);
                    continue;
                }
                if (item.Control != null) { EmitUpgrade(buffer, item.Node, item.Control.Control); continue; }
                if (EmitTurnBans(buffer, item)) continue;
                // Nothing to change: the crosswalks already show what is wanted (or no road was found); read them back now.
                VerifyCrosswalks(item);
                _batch.RemoveAt(i);
            }
            if (_batch.Count == 0) return;
            _stage = Stage.WaitPreview;
            _frames = 0; _previewFrames = 0;
        }

        // Junctions in queue order whose nodes, roads and neighbouring nodes do not overlap.
        private void TakeBatch()
        {
            var used = new HashSet<Entity>();
            for (int i = 0; i < _queue.Count && _batch.Count < _batchSize; i++)
            {
                // A junction of a batch that failed goes alone.
                bool alone = _alone.Contains(_queue[i]);
                if (alone && _batch.Count > 0) continue;
                List<Entity> near = Neighbourhood(_queue[i].Node);
                if (near.Any(used.Contains)) continue;
                used.UnionWith(near);
                _batch.Add(_queue[i]);
                _queue.RemoveAt(i--);
                if (alone) break;
            }
        }

        // The node, its roads and the nodes at their other ends.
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

        // NetToolSystem.CreateUpgrade for a node: CreationDefinition (original = node, its prefab,
        // Align | SubElevation | Upgrade | Parent) + Upgraded + Updated + a course on the node.
        private void EmitUpgrade(EntityCommandBuffer buffer, Entity node, JunctionControl control)
        {
            Node data = EntityManager.GetComponentData<Node>(node);
            Upgraded upgraded = EntityManager.HasComponent<Upgraded>(node) ? EntityManager.GetComponentData<Upgraded>(node) : default;
            upgraded.m_Flags.m_General = (upgraded.m_Flags.m_General & ~ControlFlags) | FlagsFor(control);
            float2 elevation = EntityManager.HasComponent<Elevation>(node) ? EntityManager.GetComponentData<Elevation>(node).m_Elevation : float2.zero;
            Entity definition = buffer.CreateEntity();
            buffer.AddComponent(definition, new CreationDefinition
            {
                m_Original = node,
                m_Prefab = EntityManager.GetComponentData<PrefabRef>(node).m_Prefab,
                m_Flags = CreationFlags.Align | CreationFlags.SubElevation | CreationFlags.Upgrade | CreationFlags.Parent
            });
            buffer.AddComponent(definition, upgraded);
            buffer.AddComponent(definition, default(Updated));
            buffer.AddComponent(definition, default(WorldEngineTrafficControlDefinition));
            var curve = new Bezier4x3(data.m_Position, data.m_Position, data.m_Position, data.m_Position);
            buffer.AddComponent(definition, new NetCourse
            {
                m_Curve = curve,
                m_Length = 0f,
                m_FixedIndex = -1,
                m_StartPosition = CoursePosAt(node, data, elevation, 0f, CoursePosFlags.IsFirst),
                m_EndPosition = CoursePosAt(node, data, elevation, 1f, CoursePosFlags.IsLast)
            });
        }

        private static CoursePos CoursePosAt(Entity node, Node data, float2 elevation, float delta, CoursePosFlags flags) => new CoursePos
        {
            m_Entity = node,
            m_Position = data.m_Position,
            m_Rotation = data.m_Rotation,
            m_Elevation = elevation,
            m_CourseDelta = delta,
            m_SplitPosition = 0f,
            m_Flags = flags,
            m_ParentMesh = -1
        };

        /// <summary>The node flags for a planned control: stop and give-way signs mean no lights.</summary>
        public static CompositionFlags.General FlagsFor(JunctionControl control)
        {
            switch (control)
            {
                case JunctionControl.TrafficLights: return CompositionFlags.General.TrafficLights;
                case JunctionControl.AllWayStop: return CompositionFlags.General.AllWayStop;
                case JunctionControl.Stop:
                case JunctionControl.GiveWay: return CompositionFlags.General.RemoveTrafficLights;
                default: return 0;
            }
        }

        /// <summary>The edge side flags for planned turn bans.</summary>
        public static CompositionFlags.Side FlagsFor(TurnBans bans) =>
            ((bans & TurnBans.Left) != 0 ? CompositionFlags.Side.ForbidLeftTurn : 0)
            | ((bans & TurnBans.Right) != 0 ? CompositionFlags.Side.ForbidRightTurn : 0)
            | ((bans & TurnBans.Straight) != 0 ? CompositionFlags.Side.ForbidStraight : 0);

        // One edge upgrade per road end with a ban or a crosswalk change; false when there is nothing to emit.
        private bool EmitTurnBans(EntityCommandBuffer buffer, Item item)
        {
            item.Edges.Clear();
            item.CrosswalkEdges.Clear();
            Node node = EntityManager.GetComponentData<Node>(item.Node);
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(item.Node, true);
            var edges = new List<(Entity Edge, bool AtEnd, float2 Away)>();
            for (int i = 0; i < connected.Length; i++)
            {
                Entity edge = connected[i].m_Edge;
                // Roads only: paths joined to the node (applied before this step) take no bans or crosswalks.
                if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Curve>(edge) || !EntityManager.HasComponent<global::Game.Net.Road>(edge)) continue;
                Edge e = EntityManager.GetComponentData<Edge>(edge);
                if (e.m_Start != item.Node && e.m_End != item.Node) continue;
                Bezier4x3 curve = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
                bool atEnd = e.m_End == item.Node;
                float3 tangent = atEnd ? -MathUtils.EndTangent(curve) : MathUtils.StartTangent(curve);
                edges.Add((edge, atEnd, math.normalizesafe(tangent.xz)));
            }
            // The built road leaving the node toward a planned point, or null when no single road does.
            (Entity Edge, bool AtEnd)? EdgeToward(RoadPoint point, out string failure)
            {
                float2 toward = math.normalizesafe(new float2((float)point.X, (float)point.Z) - node.m_Position.xz);
                var ranked = edges.Select(e => (e.Edge, e.AtEnd, Cosine: math.dot(e.Away, toward))).OrderByDescending(e => e.Cosine).ToArray();
                failure = string.Empty;
                if (ranked.Length != 0 && ranked[0].Cosine >= ApproachCosine && (ranked.Length == 1 || ranked[1].Cosine <= ranked[0].Cosine - 0.05f)) return (ranked[0].Edge, ranked[0].AtEnd);
                failure = "not applied: no single built road leaves the node toward the approach (best match " + (ranked.Length == 0 ? "none" : ranked[0].Cosine.ToString("0.00")) + ")";
                return null;
            }
            var byEdge = new Dictionary<Entity, (bool AtEnd, CompositionFlags.Side Flags, CompositionFlags.Side Clear, List<PlannedTurnBan> Bans)>();
            foreach (PlannedTurnBan ban in item.Bans)
            {
                (Entity Edge, bool AtEnd)? found = EdgeToward(ban.ApproachToward, out string failure);
                if (found == null) { _bansNotApplied[ban] = failure.Replace("the node", "the junction"); continue; }
                CompositionFlags.Side flags = FlagsFor(ban.Bans);
                if (!byEdge.TryGetValue(found.Value.Edge, out var current)) current = (found.Value.AtEnd, 0, 0, new List<PlannedTurnBan>());
                current.Flags |= flags;
                current.Bans.Add(ban);
                byEdge[found.Value.Edge] = current;
            }
            // Crosswalks: only where the game shows something else now (it drops an upgrade flag that changes nothing).
            foreach (PlannedCrosswalk crosswalk in item.Crosswalks)
            {
                (Entity Edge, bool AtEnd)? found = EdgeToward(crosswalk.ApproachToward, out string failure);
                if (found == null) { _crosswalksNotApplied[crosswalk] = failure; continue; }
                bool wanted = crosswalk.Change != CrosswalkChange.Remove;
                CompositionFlags.Side flag = ShowsCrosswalk(found.Value.Edge, found.Value.AtEnd) == wanted ? 0
                    : wanted ? CompositionFlags.Side.AddCrosswalk : CompositionFlags.Side.RemoveCrosswalk;
                item.CrosswalkEdges.Add((crosswalk, found.Value.Edge, found.Value.AtEnd, flag));
                if (flag == 0) continue;
                if (!byEdge.TryGetValue(found.Value.Edge, out var current)) current = (found.Value.AtEnd, 0, 0, new List<PlannedTurnBan>());
                if (current.AtEnd != found.Value.AtEnd) { item.CrosswalkEdges.RemoveAt(item.CrosswalkEdges.Count - 1); _crosswalksNotApplied[crosswalk] = "not applied: both ends of one road meet at the node"; continue; }
                current.Flags = (current.Flags & ~CrosswalkFlags) | flag;
                current.Clear |= CrosswalkFlags & ~flag;
                byEdge[found.Value.Edge] = current;
            }
            if (byEdge.Count == 0) return false;
            bool left = _city.leftHandTraffic;
            foreach (KeyValuePair<Entity, (bool AtEnd, CompositionFlags.Side Flags, CompositionFlags.Side Clear, List<PlannedTurnBan> Bans)> pair in byEdge)
            {
                // The side whose lanes arrive at the node (NetToolSystem.AddControlPoints): end node -> right, start node -> left; mirrored in left-hand traffic.
                // The crosswalk upgrade sits on the same side (the tool handles AddCrosswalk / RemoveCrosswalk with the turn bans, ~7666-7720).
                bool rightSide = pair.Value.AtEnd != left;
                EmitEdgeUpgrade(buffer, pair.Key, rightSide ? 0 : pair.Value.Flags, rightSide ? pair.Value.Flags : 0, rightSide ? 0 : pair.Value.Clear, rightSide ? pair.Value.Clear : 0);
                CompositionFlags.Side bans = pair.Value.Flags & TurnFlags;
                foreach (PlannedTurnBan ban in pair.Value.Bans) item.Edges.Add((ban, pair.Key, pair.Value.AtEnd, bans));
            }
            return true;
        }

        // Whether the node composition at this end of the edge has the game's crosswalk (General.Crosswalk).
        private bool ShowsCrosswalk(Entity edge, bool atEnd)
        {
            if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<Composition>(edge)) return false;
            Composition composition = EntityManager.GetComponentData<Composition>(edge);
            Entity end = atEnd ? composition.m_EndNode : composition.m_StartNode;
            return end != Entity.Null && EntityManager.HasComponent<NetCompositionData>(end)
                && (EntityManager.GetComponentData<NetCompositionData>(end).m_Flags.m_General & CompositionFlags.General.Crosswalk) != 0;
        }

        // One log line per node: each road end's crosswalk asked for, what the edge holds and what the game shows.
        private void VerifyCrosswalks(Item item)
        {
            if (item.CrosswalkEdges.Count == 0) return;
            var parts = new List<string>();
            foreach ((PlannedCrosswalk crosswalk, Entity edge, bool atEnd, CompositionFlags.Side asked) in item.CrosswalkEdges)
            {
                bool wanted = crosswalk.Change != CrosswalkChange.Remove;
                string? failure = null;
                CompositionFlags.Side held = 0;
                if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<Edge>(edge) || EntityManager.HasComponent<Deleted>(edge)) failure = "not applied: the game replaced the road";
                else
                {
                    if (EntityManager.HasComponent<Upgraded>(edge)) { CompositionFlags f = EntityManager.GetComponentData<Upgraded>(edge).m_Flags; held = (f.m_Left | f.m_Right) & CrosswalkFlags; }
                    if (ShowsCrosswalk(edge, atEnd) != wanted)
                        failure = wanted ? "not applied: the game shows no crosswalk there (a road without sidewalks, or no node it treats as a crossing)" : "not applied: the game kept its crosswalk";
                }
                parts.Add(crosswalk.ApproachPiece + " " + crosswalk.Change.ToString().ToLowerInvariant() + " (" + crosswalk.Reason + "): asked " + (asked == 0 ? "nothing, already shown" : asked.ToString())
                    + " at the " + (atEnd ? "end" : "start") + "; edge holds " + held + "; shows " + (failure == null ? (wanted ? "crosswalk" : "none") : (wanted ? "none" : "crosswalk")) + (failure == null ? "; set" : "; " + failure));
                if (failure == null) _crosswalksApplied++;
                else _crosswalksNotApplied[crosswalk] = failure;
            }
            Import.ImportLog.Write("crosswalks " + item.CrosswalkEdges[0].Crosswalk.Endpoint + " (" + item.CrosswalkEdges[0].Crosswalk.Feature + "): " + string.Join(" | ", parts));
        }

        // NetToolSystem.CreateUpgrade for an edge: CreationDefinition (original = edge, its prefab,
        // Align | SubElevation | Upgrade | Parent) + Upgraded + SubReplacement + Updated + a course
        // along the edge from its start node to its end node.
        private void EmitEdgeUpgrade(EntityCommandBuffer buffer, Entity edge, CompositionFlags.Side addLeft, CompositionFlags.Side addRight,
            CompositionFlags.Side clearLeft = 0, CompositionFlags.Side clearRight = 0)
        {
            Upgraded upgraded = EntityManager.HasComponent<Upgraded>(edge) ? EntityManager.GetComponentData<Upgraded>(edge) : default;
            upgraded.m_Flags.m_Left = (upgraded.m_Flags.m_Left & ~clearLeft) | addLeft;
            upgraded.m_Flags.m_Right = (upgraded.m_Flags.m_Right & ~clearRight) | addRight;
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
            buffer.AddComponent(definition, default(WorldEngineTrafficControlDefinition));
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
            if (_tempNodes.CalculateEntityCount() == 0)
            {
                if (_frames < PreviewTimeoutFrames) return;
                Discard();
                Split("not applied: the game made no change to the junction");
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
            Split("not applied: the game refused the change (" + reasons + ")");
        }

        // A batch that failed is tried again junction by junction; a single junction gets the reason.
        private void Split(string reason)
        {
            if (_batch.Count > 1)
            {
                // Back at the front, each to be tried alone.
                _queue.InsertRange(0, _batch);
                foreach (Item item in _batch) _alone.Add(item);
            }
            else if (_batch.Count == 1) NotApply(_batch[0], reason);
            _batch.Clear();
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

        // What the game shows at each junction of the batch now: its node compositions' flags. The game
        // strips an upgrade flag that changes nothing (lights where it lights anyway, no lights where it
        // has none: CompositionSelectSystem), so the composition, not the node's Upgraded, is checked.
        // One log line per junction: the flags asked for and the flags the game holds.
        private void Verify()
        {
            if (++_frames < VerifyFrames) return;
            foreach (Item item in _batch)
            {
                if (item.Control != null) VerifyControl(item.Control, item.Node);
                else { VerifyTurnBans(item); VerifyCrosswalks(item); }
            }
            _batch.Clear();
            _stage = Stage.Emit;
        }

        private void VerifyControl(PlannedJunctionControl junction, Entity node)
        {
            bool read = ShownFlags(node, out CompositionFlags.General shown);
            string? failure = null;
            if (!read) { }
            else if (junction.Control == JunctionControl.TrafficLights && (shown & CompositionFlags.General.TrafficLights) == 0)
                failure = "not applied: the game did not light the junction (it allows no traffic lights there)";
            else if (junction.Control == JunctionControl.AllWayStop && (shown & CompositionFlags.General.AllWayStop) == 0)
                failure = "not applied: the game did not make the junction an all-way stop";
            else if ((junction.Control == JunctionControl.Stop || junction.Control == JunctionControl.GiveWay) && (shown & CompositionFlags.General.TrafficLights) != 0)
                failure = "not applied: the game kept its traffic lights at the junction";
            Upgraded upgraded = EntityManager.Exists(node) && EntityManager.HasComponent<Upgraded>(node) ? EntityManager.GetComponentData<Upgraded>(node) : default;
            Import.ImportLog.Write("traffic control junction " + junction.Endpoint + " (" + junction.Feature + "): asked " + FlagsFor(junction.Control)
                + "; node upgraded " + (upgraded.m_Flags.m_General & ControlFlags) + "; compositions show " + (read ? (shown & (ControlFlags | CompositionFlags.General.Intersection)).ToString() : "nothing readable")
                + (failure == null ? "; set" : "; " + failure));
            if (failure == null) _applied++;
            else _notApplied[junction] = failure;
        }

        private void VerifyTurnBans(Item item)
        {
            foreach (var group in item.Edges.GroupBy(e => e.Edge))
            {
                Entity edge = group.Key;
                bool atEnd = group.First().AtEnd;
                CompositionFlags.Side asked = group.First().Flags;
                string? failure = null;
                CompositionFlags.Side upgradedSide = 0, shownSide = 0;
                if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<Edge>(edge) || EntityManager.HasComponent<Deleted>(edge))
                    failure = "not applied: the game replaced the approaching road";
                else
                {
                    if (EntityManager.HasComponent<Upgraded>(edge))
                    {
                        CompositionFlags f = EntityManager.GetComponentData<Upgraded>(edge).m_Flags;
                        upgradedSide = (f.m_Left | f.m_Right) & TurnFlags;
                    }
                    Composition composition = EntityManager.HasComponent<Composition>(edge) ? EntityManager.GetComponentData<Composition>(edge) : default;
                    Entity end = atEnd ? composition.m_EndNode : composition.m_StartNode;
                    if (end != Entity.Null && EntityManager.HasComponent<NetCompositionData>(end))
                    {
                        CompositionFlags f = EntityManager.GetComponentData<NetCompositionData>(end).m_Flags;
                        shownSide = (f.m_Left | f.m_Right) & TurnFlags;
                    }
                    if ((shownSide & asked) != asked)
                        failure = "not applied: the game does not hold the turn ban at the junction (it drops turn bans where it sees no intersection)";
                }
                Import.ImportLog.Write("turn ban " + group.First().Ban.Endpoint + " approach " + string.Join(", ", group.Select(g => g.Ban.ApproachPiece).Distinct())
                    + " (" + string.Join("; ", group.SelectMany(g => g.Ban.Features)) + "): asked " + asked + " at the " + (atEnd ? "end" : "start") + " of the edge; edge upgraded "
                    + upgradedSide + "; node composition shows " + shownSide + (failure == null ? "; set" : "; " + failure));
                foreach (var g in group)
                {
                    if (failure == null) _bansApplied++;
                    else _bansNotApplied[g.Ban] = failure;
                }
            }
        }

        // The general flags of the node's compositions at the ends of its roads; false when none can be read.
        private bool ShownFlags(Entity node, out CompositionFlags.General flags)
        {
            flags = 0;
            bool any = false;
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node)) return false;
            DynamicBuffer<ConnectedEdge> edges = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
            {
                Entity edge = edges[i].m_Edge;
                if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Composition>(edge) || !EntityManager.HasComponent<global::Game.Net.Road>(edge)) continue;
                Edge e = EntityManager.GetComponentData<Edge>(edge);
                Composition composition = EntityManager.GetComponentData<Composition>(edge);
                Entity end = e.m_Start == node ? composition.m_StartNode : e.m_End == node ? composition.m_EndNode : Entity.Null;
                if (end == Entity.Null || !EntityManager.HasComponent<NetCompositionData>(end)) continue;
                flags |= EntityManager.GetComponentData<NetCompositionData>(end).m_Flags.m_General;
                any = true;
            }
            return any;
        }

        private void Discard()
        {
            DestroyDefinitions();
            applyMode = ApplyMode.Clear;
            _stage = Stage.Emit;
            _settleFrames = 2;
        }

        private void NotApply(Item item, string reason)
        {
            if (item.Control != null) _notApplied[item.Control] = reason;
            foreach (PlannedTurnBan ban in item.Bans) if (!_bansNotApplied.ContainsKey(ban)) _bansNotApplied[ban] = reason;
            foreach (PlannedCrosswalk crosswalk in item.Crosswalks) if (!_crosswalksNotApplied.ContainsKey(crosswalk)) _crosswalksNotApplied[crosswalk] = reason;
        }

        private void NotApplyRest(string reason)
        {
            foreach (Item item in _batch.Concat(_queue)) NotApply(item, reason);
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
            Import.ImportLog.Write("traffic control: " + Progress + "; " + _alone.Count + " retried one at a time; not applied: "
                + string.Join("; ", _notApplied.Values.Concat(_bansNotApplied.Values).Concat(_crosswalksNotApplied.Values).GroupBy(r => r).OrderByDescending(g => g.Count()).Select(g => g.Count() + " " + g.Key)));
            _alone.Clear();
        }

        private void DestroyDefinitions()
        {
            if (_definitions.IsEmptyIgnoreFilter) return;
            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            using (NativeArray<Entity> entities = _definitions.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++) buffer.DestroyEntity(entities[i]);
        }

        // The built node at each position: within MatchMetres, the one with the most roads, then the nearest.
        private Dictionary<object, Entity> FindNodes(IReadOnlyList<(object Key, RoadPoint Position)> wanted)
        {
            var byCell = new Dictionary<long, List<(object Key, RoadPoint Position)>>();
            foreach ((object Key, RoadPoint Position) planned in wanted)
            {
                // A junction moved aside to part overlapping roads is looked up where it was built.
                (object Key, RoadPoint Position) w = (planned.Key, PermanentRoadSystem.Built(planned.Position));
                long key = Cell(new float2((float)w.Position.X, (float)w.Position.Z));
                if (!byCell.TryGetValue(key, out var list)) byCell.Add(key, list = new List<(object, RoadPoint)>());
                list.Add(w);
            }
            var best = new Dictionary<object, (Entity Node, int Roads, float Distance)>();
            using (NativeArray<Entity> entities = _nodes.ToEntityArray(Allocator.Temp))
            using (NativeArray<Node> nodes = _nodes.ToComponentDataArray<Node>(Allocator.Temp))
            {
                for (int i = 0; i < nodes.Length; i++)
                {
                    float2 p = nodes[i].m_Position.xz;
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (!byCell.TryGetValue(Cell(p + new float2(dx * CellMetres, dz * CellMetres)), out var candidates)) continue;
                            foreach ((object key, RoadPoint position) in candidates)
                            {
                                float distance = math.distance(p, new float2((float)position.X, (float)position.Z));
                                if (distance > MatchMetres) continue;
                                int roads = RoadsAt(entities[i]);
                                if (!best.TryGetValue(key, out var current) || roads > current.Roads || (roads == current.Roads && distance < current.Distance))
                                    best[key] = (entities[i], roads, distance);
                            }
                        }
                }
            }
            return best.ToDictionary(p => p.Key, p => p.Value.Node);
        }

        // The roads (not paths or tracks) meeting at a node.
        private int RoadsAt(Entity node)
        {
            DynamicBuffer<ConnectedEdge> edges = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            int roads = 0;
            for (int i = 0; i < edges.Length; i++) if (EntityManager.HasComponent<global::Game.Net.Road>(edges[i].m_Edge)) roads++;
            return roads;
        }

        private const float CellMetres = 4f;

        private static long Cell(float2 p) => ((long)math.floor(p.x / CellMetres) << 32) ^ (uint)(int)math.floor(p.y / CellMetres);

        // The error types the preview shows, from the error notification icons (as the roads read them).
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
