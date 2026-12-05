using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using Transform = Game.Objects.Transform;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Trial (experiments.txt "parking=build"): builds one mapped parking lot in the game, to look at.
    /// <para>
    /// The pavement is one of the game's surface areas, created the way Game.Tools.GenerateAreasSystem
    /// reads it (Game.dll 1.7.0f1, read with ilspycmd on 2026-12-05): a definition with
    /// CreationDefinition (CreationFlags.Permanent), the outline as a closed Game.Areas.Node ring with
    /// elevation float.MinValue (the game then lays each node on the ground) and Updated.
    /// </para>
    /// <para>
    /// Each stall is the game's parking marking object, created from its ObjectData archetype as the
    /// trees are. Its parking lane only finds a driving lane among the lanes of the object's owner or
    /// of the net it is attached to (Game.Net.LaneConnectionSystem.FindParkingConnection), so a stall
    /// beside a built road (the mapped aisle) gets Game.Objects.Attached to that road. Whether the game
    /// then leaves the stall where it is and links its lane is what <see cref="Check"/> reads back.
    /// </para>
    /// </summary>
    public sealed class ParkingLotWriter
    {
        private static readonly string[] SurfaceNames = { "Asphalt Surface 01", "Pavement Surface 01", "Concrete Surface 01" };
        private const string StallName = "ParkingLotDecal01";

        private readonly World _world;
        private readonly EntityManager _manager;
        private readonly List<(Entity Stall, float3 At, bool Attached)> _stalls = new List<(Entity, float3, bool)>();
        private Entity _surface, _stall;
        private int _areasBefore;

        public ParkingLotWriter(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _manager = world.EntityManager;
        }

        /// <summary>The middle of the lot built, for the camera.</summary>
        public float3 Centre { get; private set; }

        /// <summary>
        /// The lot to try: laid out on mapped aisles, of a size that is easy to judge, nearest the middle of the map.
        /// </summary>
        public static ParkingArea? Choose(ParkingAreas areas)
        {
            ParkingArea[] laid = areas.Areas.Where(a => a.Layout.Skipped.Length == 0).ToArray();
            ParkingArea[] good = laid.Where(a => a.Layout.Aisles.Any(x => x.Mapped) && a.Layout.Stalls.Count >= 30 && a.Layout.Stalls.Count <= 200).ToArray();
            return (good.Length != 0 ? good : laid).OrderBy(a => Math.Abs(a.Layout.Outline.Average(p => p.X)) + Math.Abs(a.Layout.Outline.Average(p => p.Z))).FirstOrDefault();
        }

        /// <summary>
        /// Builds the lot; must run before the game's ModificationSystem in the frame (see <see cref="BeforeModificationRunner"/>).
        /// Returns what was found and made, for the log and the report.
        /// </summary>
        public string Build(ParkingArea area)
        {
            var text = new System.Text.StringBuilder("Parking lot trial, " + area.SourceId + ": ");
            _surface = FindPrefab<AreaData>(SurfaceNames, out string surfaceName);
            _stall = FindPrefab<ObjectData>(new[] { StallName }, out _);
            if (_surface == Entity.Null) return text.Append("no surface to pave with (none of ").Append(string.Join(", ", SurfaceNames)).Append(')').ToString();
            if (_stall == Entity.Null) return text.Append("the game has no '").Append(StallName).Append("' marking").ToString();

            // What the game's marking is: its size, whether an attached one is moved onto its road, and the parking lane it carries.
            var spec = new ParkingSpec();
            float slotWidth = 0f, slotDepth = 0f;
            ObjectGeometryData geometry = _manager.HasComponent<ObjectGeometryData>(_stall) ? _manager.GetComponentData<ObjectGeometryData>(_stall) : default;
            text.Append("marking '").Append(StallName).Append("' is ").Append(F(geometry.m_Size.x)).Append(" x ").Append(F(geometry.m_Size.z)).Append(" m");
            bool movedWhenAttached = _manager.HasComponent<PlaceableObjectData>(_stall)
                && (_manager.GetComponentData<PlaceableObjectData>(_stall).m_Flags & Game.Objects.PlacementFlags.CanOverlap) == 0;
            text.Append(movedWhenAttached ? ", placeable without CanOverlap (attached to a road, the game would move it onto the road)" : ", placeable with CanOverlap");
            if (_manager.HasBuffer<Game.Prefabs.SubLane>(_stall))
                foreach (Game.Prefabs.SubLane lane in _manager.GetBuffer<Game.Prefabs.SubLane>(_stall, true))
                {
                    text.Append("; lane nodes ").Append(lane.m_NodeIndex.x).Append('/').Append(lane.m_NodeIndex.y);
                    text.Append(" from (").Append(F(lane.m_Curve.a.x)).Append(", ").Append(F(lane.m_Curve.a.z)).Append(") to (").Append(F(lane.m_Curve.d.x)).Append(", ").Append(F(lane.m_Curve.d.z)).Append(')');
                    if (_manager.HasComponent<ParkingLaneData>(lane.m_Prefab))
                    {
                        ParkingLaneData slot = _manager.GetComponentData<ParkingLaneData>(lane.m_Prefab);
                        // One marking is one slot: the next one starts a slot interval on, so neighbours share a line.
                        if (slot.m_SlotInterval >= 1.5f && slot.m_SlotInterval <= 8f) slotWidth = slot.m_SlotInterval;
                        if (slot.m_SlotSize.y >= 3f && slot.m_SlotSize.y <= 8f) slotDepth = slot.m_SlotSize.y;
                        text.Append(" slot ").Append(F(slot.m_SlotSize.x)).Append(" x ").Append(F(slot.m_SlotSize.y)).Append(" m, angle ").Append(F(slot.m_SlotAngle)).Append(", interval ").Append(F(slot.m_SlotInterval));
                    }
                }
            if (slotWidth > 0f) spec.StallWidth = slotWidth;
            else if (geometry.m_Size.x >= 1.5f && geometry.m_Size.x <= 8f) spec.StallWidth = geometry.m_Size.x;
            if (slotDepth > 0f) spec.StallDepth = slotDepth;
            else if (geometry.m_Size.z >= 3f && geometry.m_Size.z <= 8f) spec.StallDepth = geometry.m_Size.z;

            // The built roads over the lot: the mapped aisles when the Import built them.
            float2 min = new float2((float)area.Layout.Outline.Min(p => p.X), (float)area.Layout.Outline.Min(p => p.Z)) - 20f;
            float2 max = new float2((float)area.Layout.Outline.Max(p => p.X), (float)area.Layout.Outline.Max(p => p.Z)) + 20f;
            Centre = new float3((min.x + max.x) / 2f, 0f, (min.y + max.y) / 2f);
            var roads = new List<(Entity Edge, Bezier4x3 Curve, float Width)>();
            EntityQuery edges = _manager.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Road>(), ComponentType.ReadOnly<Curve>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            try
            {
                using (NativeArray<Entity> all = edges.ToEntityArray(Allocator.Temp))
                    foreach (Entity edge in all)
                    {
                        Bezier4x3 c = _manager.GetComponentData<Curve>(edge).m_Bezier;
                        float2 lo = math.min(math.min(c.a.xz, c.b.xz), math.min(c.c.xz, c.d.xz)), hi = math.max(math.max(c.a.xz, c.b.xz), math.max(c.c.xz, c.d.xz));
                        if (math.any(hi < min) || math.any(lo > max)) continue;
                        Entity prefab = _manager.GetComponentData<PrefabRef>(edge).m_Prefab;
                        float width = _manager.HasComponent<NetGeometryData>(prefab) ? _manager.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth : 8f;
                        roads.Add((edge, c, width));
                    }
            }
            finally { edges.Dispose(); }
            if (roads.Count != 0)
            {
                // The aisle is as wide as the roads built along the mapped aisles, so no stall lies on a road.
                float[] along = area.Layout.Aisles.Where(a => a.Mapped).Select(a =>
                {
                    float2 mid = new float2((float)(a.A.X + a.B.X) / 2f, (float)(a.A.Z + a.B.Z) / 2f);
                    return roads.OrderBy(r => MathUtils.Distance(r.Curve.xz, mid, out _)).Select(r => MathUtils.Distance(r.Curve.xz, mid, out _) <= 4f ? r.Width : 0f).First();
                }).Where(w => w > 0f).ToArray();
                if (along.Length != 0) spec.AisleWidth = Math.Max(spec.AisleWidth, along.Max());
            }
            text.Append("; ").Append(roads.Count).Append(" built road pieces over the lot, aisle taken as ").Append(F((float)spec.AisleWidth)).Append(" m wide");

            ParkingLotLayout layout = ParkingLots.Layout(area.Layout.Outline, area.MappedAisles, spec);
            if (layout.Skipped.Length != 0) return text.Append("; with the game's sizes it is not laid out: ").Append(layout.Skipped).ToString();

            // The pavement.
            EntityQuery areas = _manager.CreateEntityQuery(ComponentType.ReadOnly<Area>(), ComponentType.ReadOnly<Game.Areas.Surface>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            try { _areasBefore = areas.CalculateEntityCount(); }
            finally { areas.Dispose(); }
            Entity definition = _manager.CreateEntity(ComponentType.ReadWrite<CreationDefinition>(), ComponentType.ReadWrite<Game.Areas.Node>(), ComponentType.ReadWrite<Updated>());
            _manager.SetComponentData(definition, new CreationDefinition { m_Prefab = _surface, m_Flags = CreationFlags.Permanent, m_RandomSeed = unchecked((int)area.WayId) });
            DynamicBuffer<Game.Areas.Node> nodes = _manager.GetBuffer<Game.Areas.Node>(definition);
            IReadOnlyList<RoadPoint> ring = layout.Outline;
            int count = ring.Count > 1 && ring[0].X == ring[ring.Count - 1].X && ring[0].Z == ring[ring.Count - 1].Z ? ring.Count - 1 : ring.Count;
            for (int i = 0; i <= count; i++)
                nodes.Add(new Game.Areas.Node(new float3((float)ring[i % count].X, 0f, (float)ring[i % count].Z), float.MinValue));
            _definition = definition;
            text.Append("; pavement '").Append(surfaceName).Append("' with ").Append(count).Append(" corners");

            _layout = layout;
            _reach = (float)(spec.AisleWidth / 2d + spec.StallDepth / 2d) + 1.5f;
            _roads = roads.Select(r => (r.Edge, r.Curve)).ToList();
            _corner = new float2((float)ring[0].X, (float)ring[0].Z);
            return text.ToString();
        }

        private ParkingLotLayout? _layout;
        private List<(Entity Edge, Bezier4x3 Curve)> _roads = new List<(Entity, Bezier4x3)>();
        private float2 _corner;
        private float _reach;
        private Entity _lot, _carrier;

        /// <summary>
        /// Some frames after <see cref="Build"/>, again before the game's ModificationSystem: the stalls, owned by the lot.
        /// <para>
        /// In the editor the game makes an object's lanes only when the object has an owner (Game.Net.LaneSystem:
        /// "m_EditorMode &amp;&amp; !chunk.Has(Owner)" skips it), and a parking lane looks for its driving lane among the
        /// lanes, sub-nets and sub-areas of its topmost owner (Game.Net.LaneConnectionSystem.FindParkingConnection).
        /// So, the arrangement the Parking Lot Tool mod uses (161156, GPL-3.0, read for the technique only): the
        /// pavement area is the lot and gets SubNet and SubObject buffers; a carrier entity (PrefabRef, SubObject,
        /// SubNet, owned by the lot) owns every stall, so the area's own sub-object upkeep never sees them; each
        /// stall is also attached to the carrier; and the built roads beside the stalls (the mapped aisles) become
        /// the lot's sub-nets.
        /// </para>
        /// </summary>
        public string PlaceStalls()
        {
            ParkingLotLayout layout = _layout ?? throw new InvalidOperationException("no lot was laid out");
            if (_definition != Entity.Null && _manager.Exists(_definition)) _manager.DestroyEntity(_definition);
            _definition = Entity.Null;

            // The pavement the game made of the definition.
            _lot = Entity.Null;
            EntityQuery areas = _manager.CreateEntityQuery(ComponentType.ReadOnly<Area>(), ComponentType.ReadOnly<Game.Areas.Surface>(), ComponentType.ReadOnly<Game.Areas.Node>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            try
            {
                using (NativeArray<Entity> all = areas.ToEntityArray(Allocator.Temp))
                    foreach (Entity area in all)
                    {
                        if (_manager.GetComponentData<PrefabRef>(area).m_Prefab != _surface) continue;
                        DynamicBuffer<Game.Areas.Node> nodes = _manager.GetBuffer<Game.Areas.Node>(area, true);
                        for (int i = 0; i < nodes.Length; i++)
                            if (math.distance(nodes[i].m_Position.xz, _corner) < 0.05f) { _lot = area; break; }
                        if (_lot != Entity.Null) break;
                    }
            }
            finally { areas.Dispose(); }
            if (_lot == Entity.Null) return "Parking lot trial: the game made no pavement of the outline, so no stalls were placed";

            if (!_manager.HasBuffer<Game.Net.SubNet>(_lot)) _manager.AddBuffer<Game.Net.SubNet>(_lot);
            if (!_manager.HasBuffer<Game.Objects.SubObject>(_lot)) _manager.AddBuffer<Game.Objects.SubObject>(_lot);
            _carrier = _manager.CreateEntity(ComponentType.ReadWrite<PrefabRef>(), ComponentType.ReadWrite<Game.Objects.SubObject>(), ComponentType.ReadWrite<Game.Net.SubNet>(), ComponentType.ReadWrite<Owner>());
            _manager.SetComponentData(_carrier, new PrefabRef { m_Prefab = _surface });
            _manager.SetComponentData(_carrier, new Owner(_lot));

            TerrainHeightData heights = _world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
            EntityArchetype archetype = _manager.GetComponentData<ObjectData>(_stall).m_Archetype;
            bool ownLanes;
            using (NativeArray<ComponentType> types = archetype.GetComponentTypes())
                ownLanes = types.Any(t => t.TypeIndex == TypeManager.GetTypeIndex<Game.Net.SubLane>());
            var aisles = new HashSet<Entity>();
            _stalls.Clear();
            foreach (ParkingStall stall in layout.Stalls)
            {
                float x = (float)stall.Centre.X, z = (float)stall.Centre.Z;
                var position = new float3(x, TerrainUtils.SampleHeight(ref heights, new float3(x, 0f, z)), z);
                quaternion rotation = quaternion.LookRotationSafe(new float3(-(float)stall.HeadingX, 0f, -(float)stall.HeadingZ), math.up()); // the marking's open end is at its back (seen in the game, 2026-12-05): it faces the aisle
                Entity entity = _manager.CreateEntity(archetype);
                _manager.SetComponentData(entity, new Transform(position, rotation));
                _manager.SetComponentData(entity, new PrefabRef { m_Prefab = _stall });
                if (_manager.HasComponent<PseudoRandomSeed>(entity))
                    _manager.SetComponentData(entity, new PseudoRandomSeed((ushort)(_stalls.Count * 7919)));
                if (_manager.HasComponent<Owner>(entity)) _manager.SetComponentData(entity, new Owner(_carrier));
                else _manager.AddComponentData(entity, new Owner(_carrier));
                if (_manager.HasComponent<Attached>(entity)) _manager.SetComponentData(entity, new Attached(_carrier, Entity.Null, 0f));
                else _manager.AddComponentData(entity, new Attached(_carrier, Entity.Null, 0f));

                Entity beside = Entity.Null;
                float best = _reach;
                foreach ((Entity Edge, Bezier4x3 Curve) road in _roads)
                {
                    float d = MathUtils.Distance(road.Curve.xz, position.xz, out _);
                    if (d < best) { best = d; beside = road.Edge; }
                }
                if (beside != Entity.Null) aisles.Add(beside);
                _stalls.Add((entity, position, beside != Entity.Null));
            }

            // The aisles: the built roads beside the stalls become the lot's own.
            int owned = 0;
            foreach (Entity edge in aisles)
            {
                if (!_manager.Exists(edge) || _manager.HasComponent<Owner>(edge)) continue;
                _manager.AddComponentData(edge, new Owner(_lot));
                _manager.GetBuffer<Game.Net.SubNet>(_lot).Add(new Game.Net.SubNet(edge));
                owned++;
            }
            return "Parking lot trial, stalls: " + _stalls.Count + " markings placed, owned by the lot through a carrier; the marking "
                + (ownLanes ? "carries its own lane buffer" : "has NO lane buffer of its own") + "; " + _stalls.Count(s => s.Attached) + " have a built road beside them; "
                + owned + " of " + aisles.Count + " road pieces beside stalls made the lot's own";
        }

        private Entity _definition;

        /// <summary>
        /// Some frames after <see cref="Build"/>: whether the pavement exists, whether the markings stayed where they were
        /// put, and how many of their parking lanes the game linked to a driving lane.
        /// </summary>
        public string Check()
        {
            int areasNow;
            EntityQuery areas = _manager.CreateEntityQuery(ComponentType.ReadOnly<Area>(), ComponentType.ReadOnly<Game.Areas.Surface>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            try { areasNow = areas.CalculateEntityCount(); }
            finally { areas.Dispose(); }

            int alive = 0, moved = 0, lanes = 0, parking = 0, linked = 0, walk = 0, linkedLoose = 0, parkingLoose = 0;
            foreach ((Entity Stall, float3 At, bool Attached) stall in _stalls)
            {
                if (!_manager.Exists(stall.Stall) || _manager.HasComponent<Deleted>(stall.Stall)) continue;
                alive++;
                if (math.distance(_manager.GetComponentData<Transform>(stall.Stall).m_Position, stall.At) > 0.1f) moved++;
                if (!_manager.HasBuffer<Game.Net.SubLane>(stall.Stall)) continue;
                foreach (Game.Net.SubLane lane in _manager.GetBuffer<Game.Net.SubLane>(stall.Stall, true))
                {
                    lanes++;
                    if (!_manager.HasComponent<Game.Net.ParkingLane>(lane.m_SubLane)) continue;
                    bool hasRoad = _manager.HasComponent<LaneConnection>(lane.m_SubLane) && _manager.GetComponentData<LaneConnection>(lane.m_SubLane).m_StartLane != Entity.Null;
                    if (stall.Attached)
                    {
                        parking++;
                        if (hasRoad) linked++;
                        if (_manager.HasComponent<LaneConnection>(lane.m_SubLane) && _manager.GetComponentData<LaneConnection>(lane.m_SubLane).m_EndLane != Entity.Null) walk++;
                    }
                    else
                    {
                        parkingLoose++;
                        if (hasRoad) linkedLoose++;
                    }
                }
            }
            return "Parking lot trial, read back: surface areas on the map " + _areasBefore + " before, " + areasNow + " now; "
                + alive + " of " + _stalls.Count + " markings exist, " + moved + " were moved by the game; " + lanes + " lanes under them; markings with a road beside them: "
                + linked + " of " + parking + " parking lanes linked to a driving lane, " + walk + " to a walking lane; markings without one: "
                + linkedLoose + " of " + parkingLoose + " linked; the lot " + (_lot != Entity.Null && _manager.Exists(_lot) ? "has " + _manager.GetBuffer<Game.Net.SubNet>(_lot, true).Length + " sub-nets and " + _manager.GetBuffer<Game.Objects.SubObject>(_lot, true).Length + " sub-objects" : "is gone")
                + ", the carrier " + (_carrier != Entity.Null && _manager.Exists(_carrier) ? "has " + _manager.GetBuffer<Game.Objects.SubObject>(_carrier, true).Length + " sub-objects" : "is gone");
        }

        /// <summary>The first enabled prefab with one of the names that has the component.</summary>
        private Entity FindPrefab<T>(string[] names, out string found)
            where T : unmanaged, IComponentData
        {
            PrefabSystem prefabs = _world.GetOrCreateSystemManaged<PrefabSystem>();
            var byName = new Dictionary<string, Entity>(StringComparer.Ordinal);
            EntityQuery query = _manager.CreateEntityQuery(ComponentType.ReadOnly<T>(), ComponentType.ReadOnly<PrefabData>());
            try
            {
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                    foreach (Entity entity in entities)
                        if (_manager.IsComponentEnabled<PrefabData>(entity) && prefabs.TryGetPrefab(entity, out PrefabBase prefab) && Array.IndexOf(names, prefab.name) >= 0)
                            byName[prefab.name] = entity;
            }
            finally { query.Dispose(); }
            foreach (string name in names)
                if (byName.TryGetValue(name, out Entity entity)) { found = name; return entity; }
            found = string.Empty;
            return Entity.Null;
        }

        private static string F(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
