using System;
using System.Collections.Generic;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using WorldEngine.Core.Roads;
using WorldEngine.Mod.Import;
using RoadType = WorldEngine.Core.Roads.RoadType;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Read-only road-prefab inspection: builds Core's road catalogue from the running game's
    /// road prefabs that ship with the game. Creates no entities.
    /// </summary>
    public sealed class RoadPrefabCapabilityInspector
    {
        private readonly World _world;

        public RoadPrefabCapabilityInspector(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
        }

        public bool TryResolveStablePrefab(string stablePrefabId, out RoadPrefabSelection selection)
        {
            selection = null!;
            if (string.IsNullOrWhiteSpace(stablePrefabId)) return false;
            EntityManager manager = _world.EntityManager;
            PrefabSystem prefabSystem = PrefabSystem();
            if (_world.GetExistingSystemManaged<ImportSystem>() is { } import
                && import.TryGetRoadBuilderPrefab(stablePrefabId, out PrefabBase custom)
                && prefabSystem.TryGetEntity(custom, out Entity registered) && manager.Exists(registered)
                && manager.HasComponent<RoadData>(registered) && manager.HasComponent<NetGeometryData>(registered)
                && manager.HasComponent<PlaceableNetData>(registered))
            {
                selection = new RoadPrefabSelection(registered, custom, manager.GetComponentData<RoadData>(registered),
                    manager.GetComponentData<NetGeometryData>(registered), manager.GetComponentData<PlaceableNetData>(registered));
                return true;
            }
            EntityQuery query = RoadPrefabQuery(manager);
            try
            {
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < entities.Length; i++)
                    {
                        Entity entity = entities[i];
                        if (!prefabSystem.TryGetPrefab(entity, out PrefabBase prefab) || prefab == null) continue;
                        if (!RoadPrefabOriginInspector.Observe(prefab).DefaultEligible) continue;
                        if (!StringComparer.Ordinal.Equals(prefab.GetPrefabID().ToString(), stablePrefabId)) continue;
                        selection = new RoadPrefabSelection(entity, prefab,
                            manager.GetComponentData<RoadData>(entity),
                            manager.GetComponentData<NetGeometryData>(entity),
                            manager.GetComponentData<PlaceableNetData>(entity));
                        return true;
                    }
                }
                return false;
            }
            finally { query.Dispose(); }
        }

        // Explicit prefab only. The Import exports and resolves only the recipes that pass measurement.
        internal (RoadType Road, HeightRange? Elevation, bool Elevated, bool Tunnel)? MeasureRegisteredRoad(PrefabBase prefab,
            BufferLookup<NetSubSection> subsections, BufferLookup<NetSectionPiece> sectionPieces)
        {
            EntityManager manager = _world.EntityManager;
            if (!PrefabSystem().TryGetEntity(prefab, out Entity entity) || !manager.Exists(entity)
                || !manager.HasComponent<RoadData>(entity) || !manager.HasComponent<NetGeometryData>(entity)
                || !manager.HasComponent<PlaceableNetData>(entity) || !manager.HasComponent<NetData>(entity)
                || !manager.HasBuffer<NetGeometrySection>(entity)) return null;
            RoadType? road = Describe(entity, prefab);
            if (road == null) return null;

            var sections = manager.GetBuffer<NetGeometrySection>(entity, true).AsNativeArray();
            using var pieces = new NativeList<NetCompositionPiece>(Allocator.Temp);
            NetCompositionHelpers.GetCompositionPieces(pieces, sections, default, subsections, sectionPieces);
            var groundPieces = new HashSet<Entity>();
            foreach (NetCompositionPiece piece in pieces) groundPieces.Add(piece.m_Piece);

            HeightRange? elevation = Range(manager.GetComponentData<PlaceableNetData>(entity).m_ElevationRange);
            return (road, elevation,
                elevation is { Max: > 0 } && HasVariant(CompositionFlags.General.Elevated),
                elevation is { Min: < 0 } && HasVariant(CompositionFlags.General.Tunnel));

            bool HasVariant(CompositionFlags.General variant)
            {
                pieces.Clear();
                NetCompositionHelpers.GetCompositionPieces(pieces, sections, new CompositionFlags(variant, 0, 0), subsections, sectionPieces);
                bool hasVariantPiece = false, hasCarLane = false;
                foreach (NetCompositionPiece piece in pieces)
                {
                    hasVariantPiece |= !groundPieces.Contains(piece.m_Piece);
                    if (!manager.HasBuffer<NetPieceLane>(piece.m_Piece)) continue;
                    foreach (NetPieceLane lane in manager.GetBuffer<NetPieceLane>(piece.m_Piece, true))
                        if (manager.HasComponent<CarLaneData>(lane.m_Lane)
                            && (manager.GetComponentData<CarLaneData>(lane.m_Lane).m_RoadTypes & RoadTypes.Car) != 0)
                            hasCarLane = true;
                }
                return hasVariantPiece && hasCarLane;
            }
        }

        /// <summary>
        /// Ticket 178: the ground composition an edge of a registered prefab gets with these upgrade flags
        /// (the Upgraded flags the import's definition carries). CompositionSelectSystem.GetEdgeFlags gives an
        /// edge its Upgraded flags, the Edge flag and the prefab's own NetGeometryEdgeState states;
        /// NetCompositionHelpers then selects its pieces and measures its width. Road Builder sets the
        /// TramTrack edge states only for a road with an unconditional tram track lane
        /// (NetworkPrefabGenerationUtil.GenerateEdgeStates through FindLanes, which skips pieces with
        /// requirements), so the tram pieces of a tram-option section come from the PrimaryTrack upgrade,
        /// as on stock roads. Counts its car lanes and tram track lanes by direction, with the default
        /// composition's direction rule (TryCountDefaultCompositionLanes), and describes the edge states,
        /// final flags and pieces. Null when a native element is missing.
        /// </summary>
        internal (int CarForward, int CarBackward, int TramForward, int TramBackward, float Width, string Detail)? MeasureEdgeComposition(PrefabBase prefab,
            CompositionFlags upgrade, BufferLookup<NetSubSection> subsections, BufferLookup<NetSectionPiece> sectionPieces,
            ComponentLookup<NetPieceData> pieceData, ComponentLookup<NetVertexMatchData> vertexMatch)
        {
            EntityManager manager = _world.EntityManager;
            PrefabSystem registry = PrefabSystem();
            if (!registry.TryGetEntity(prefab, out Entity entity) || !manager.Exists(entity) || !manager.HasBuffer<NetGeometrySection>(entity))
                return null;
            var flags = upgrade;
            flags.m_General |= CompositionFlags.General.Edge;
            var detail = new System.Text.StringBuilder();
            if (manager.HasBuffer<NetGeometryEdgeState>(entity))
            {
                DynamicBuffer<NetGeometryEdgeState> edgeStates = manager.GetBuffer<NetGeometryEdgeState>(entity, true);
                detail.Append("edge states=").Append(edgeStates.Length);
                CompositionFlags states = default;
                foreach (NetGeometryEdgeState state in edgeStates)
                {
                    bool applies = NetCompositionHelpers.TestEdgeFlags(state, flags);
                    if (applies) states |= state.m_State;
                    detail.Append(" [").Append(Flags(state.m_State)).Append(applies ? "" : " (not applied)").Append(']');
                }
                flags |= states;
            }
            else detail.Append("edge states=none");
            detail.Append("; flags ").Append(Flags(flags)).Append("; pieces");
            var sections = manager.GetBuffer<NetGeometrySection>(entity, true).AsNativeArray();
            using var pieces = new NativeList<NetCompositionPiece>(Allocator.Temp);
            NetCompositionHelpers.GetCompositionPieces(pieces, sections, flags, subsections, sectionPieces);
            int carForward = 0, carBackward = 0, tramForward = 0, tramBackward = 0;
            foreach (NetCompositionPiece piece in pieces)
            {
                if (!manager.Exists(piece.m_Piece) || !pieceData.HasComponent(piece.m_Piece)) return null;
                detail.Append(' ').Append(registry.GetPrefabName(piece.m_Piece)).Append((piece.m_SectionFlags & NetSectionFlags.Invert) != 0 ? " (inverted)" : "");
                if (!manager.HasBuffer<NetPieceLane>(piece.m_Piece)) { detail.Append(" {};"); continue; }
                bool sectionInverts = ((piece.m_SectionFlags & NetSectionFlags.Invert) != 0) != ((piece.m_SectionFlags & NetSectionFlags.FlipLanes) != 0);
                var laneNames = new List<string>();
                foreach (NetPieceLane pieceLane in manager.GetBuffer<NetPieceLane>(piece.m_Piece, true))
                {
                    Entity lane = pieceLane.m_Lane;
                    if (!manager.Exists(lane) || !manager.HasComponent<NetLaneData>(lane)) return null;
                    LaneFlags laneFlags = manager.GetComponentData<NetLaneData>(lane).m_Flags | pieceLane.m_ExtraFlags;
                    bool backward = sectionInverts || (laneFlags & LaneFlags.Invert) != 0;
                    TrackTypes tracks = manager.HasComponent<TrackLaneData>(lane) ? manager.GetComponentData<TrackLaneData>(lane).m_TrackTypes : TrackTypes.None;
                    laneNames.Add(registry.GetPrefabName(lane) + (tracks != TrackTypes.None ? " track=" + tracks : "") + (backward ? " backward" : ""));
                    if ((tracks & TrackTypes.Tram) != 0 && (laneFlags & LaneFlags.Twoway) == 0)
                    {
                        if (backward) tramBackward++; else tramForward++;
                    }
                    if (manager.HasComponent<ParkingLaneData>(lane) || !manager.HasComponent<CarLaneData>(lane)
                        || (manager.GetComponentData<CarLaneData>(lane).m_RoadTypes & RoadTypes.Car) == 0
                        || (laneFlags & (LaneFlags.PublicOnly | LaneFlags.BicyclesOnly | LaneFlags.Twoway)) != 0) continue;
                    if (backward) carBackward++; else carForward++;
                }
                detail.Append(" {").Append(string.Join(", ", laneNames)).Append("};");
            }
            var composition = new NetCompositionData { m_Flags = flags };
            NetCompositionHelpers.CalculateCompositionData(ref composition, pieces.AsArray(), pieceData, vertexMatch);
            return (carForward, carBackward, tramForward, tramBackward, composition.m_Width, detail.ToString());

            static string Flags(CompositionFlags f) => "general=" + f.m_General + " left=" + f.m_Left + " right=" + f.m_Right;
        }

        /// <summary>
        /// The placeable track prefab (TrackData: train, tram or subway track, not a road) with this
        /// stable identity that ships with the game.
        /// </summary>
        public bool TryResolveTrackPrefab(string stablePrefabId, out Entity prefabEntity)
        {
            prefabEntity = Entity.Null;
            if (string.IsNullOrWhiteSpace(stablePrefabId)) return false;
            PrefabSystem prefabSystem = PrefabSystem();
            EntityQuery query = TrackPrefabQuery(_world.EntityManager);
            try
            {
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                    for (int i = 0; i < entities.Length; i++)
                    {
                        if (!prefabSystem.TryGetPrefab(entities[i], out PrefabBase prefab) || prefab == null) continue;
                        if (!RoadPrefabOriginInspector.Observe(prefab).DefaultEligible) continue;
                        if (!StringComparer.Ordinal.Equals(prefab.GetPrefabID().ToString(), stablePrefabId)) continue;
                        prefabEntity = entities[i];
                        return true;
                    }
                return false;
            }
            finally { query.Dispose(); }
        }

        /// <summary>Every placeable road prefab that ships with the game (mod and asset prefabs excluded), and every track prefab.</summary>
        public RoadCatalogue BuildCatalogue()
        {
            EntityManager manager = _world.EntityManager;
            PrefabSystem prefabSystem = PrefabSystem();
            EntityQuery query = RoadPrefabQuery(manager);
            try
            {
                Dictionary<string, RoadType> types = new Dictionary<string, RoadType>(StringComparer.Ordinal);
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < entities.Length; i++)
                    {
                        Entity entity = entities[i];
                        PrefabBase prefab;
                        try { if (!prefabSystem.TryGetPrefab(entity, out prefab)) prefab = null!; }
                        catch (Exception) { prefab = null!; }
                        if (prefab == null || !RoadPrefabOriginInspector.Observe(prefab).DefaultEligible) continue;
                        RoadType? type = Describe(entity, prefab);
                        if (type != null && !types.ContainsKey(type.PrefabId)) types.Add(type.PrefabId, type);
                    }
                }
                // The game's walking and cycling paths (ticket #54) go in the same catalogue.
                return new RoadCatalogue(global::Game.Version.current.fullVersion, types.Values, string.Empty, Tracks(prefabSystem), new PathPrefabCapabilityInspector(_world).Describe());
            }
            finally { query.Dispose(); }
        }

        // Track prefabs by capability (TrackData on a placeable net that is not a road), in the
        // order the game lists them; the first of a stable identity wins.
        private List<TrackType> Tracks(PrefabSystem prefabSystem)
        {
            var tracks = new Dictionary<string, TrackType>(StringComparer.Ordinal);
            EntityQuery query = TrackPrefabQuery(_world.EntityManager);
            try
            {
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                    for (int i = 0; i < entities.Length; i++)
                    {
                        PrefabBase prefab;
                        try { if (!prefabSystem.TryGetPrefab(entities[i], out prefab)) prefab = null!; }
                        catch (Exception) { prefab = null!; }
                        if (prefab == null || !RoadPrefabOriginInspector.Observe(prefab).DefaultEligible) continue;
                        TrackType? track = DescribeTrack(entities[i], prefab);
                        if (track != null && !tracks.ContainsKey(track.PrefabId)) tracks.Add(track.PrefabId, track);
                    }
            }
            finally { query.Dispose(); }
            return new List<TrackType>(tracks.Values);
        }

        private static EntityQuery TrackPrefabQuery(EntityManager manager) => manager.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[]
            {
                ComponentType.ReadOnly<PrefabData>(),
                ComponentType.ReadOnly<NetData>(),
                ComponentType.ReadOnly<PlaceableNetData>(),
                ComponentType.ReadOnly<TrackData>(),
                ComponentType.ReadOnly<NetGeometryData>()
            },
            None = new[] { ComponentType.ReadOnly<RoadData>() }
        });

        // TrackData.m_TrackType (Game.Net.TrackTypes flags) gives the kind; one kind per track type.
        private TrackType? DescribeTrack(Entity entity, PrefabBase prefab)
        {
            EntityManager manager = _world.EntityManager;
            TrackData track = manager.GetComponentData<TrackData>(entity);
            NetGeometryData geometry = manager.GetComponentData<NetGeometryData>(entity);
            PlaceableNetData placeable = manager.GetComponentData<PlaceableNetData>(entity);
            if (!(geometry.m_DefaultWidth > 0f) || float.IsInfinity(geometry.m_DefaultWidth)) return null;
            TrackKind kind;
            if (track.m_TrackType == TrackTypes.Train) kind = TrackKind.Train;
            else if (track.m_TrackType == TrackTypes.Tram) kind = TrackKind.Tram;
            else if (track.m_TrackType == TrackTypes.Subway) kind = TrackKind.Subway;
            else return null;
            bool requireElevated = (geometry.m_Flags & GeometryFlags.RequireElevated) != 0;
            bool onGround = !requireElevated && placeable.m_ElevationRange.min <= 0f && placeable.m_ElevationRange.max >= 0f;
            // NetInitializeSystem sets UpgradeOnly for an upgrade net that is not also standalone.
            bool upgradeOnly = (placeable.m_PlacementFlags & PlacementFlags.UpgradeOnly) != 0;
            float minEdge = geometry.m_EdgeLengthRange.min;
            bool known = TryCountDefaultCompositionLanes(entity, out LaneCounts lanes);
            int total = lanes.TrackForward + lanes.TrackBackward + lanes.TrackTwoWay;
            bool oneWay = known && total > 0 && lanes.TrackTwoWay == 0 && (lanes.TrackForward == 0 || lanes.TrackBackward == 0);
            return new TrackType(prefab.GetPrefabID().ToString(), geometry.m_DefaultWidth, kind, known ? (int?)total : null, oneWay, onGround, upgradeOnly,
                minEdge >= 0f && !float.IsInfinity(minEdge) ? (double?)minEdge : null, Range(geometry.m_DefaultHeightRange));
        }

        /// <summary>
        /// One comment line per upgrade prefab that ships with the game (PlaceableNetData with
        /// PlacementFlags.IsUpgrade): its name and the composition flags it sets and unsets, as
        /// evidence of the vanilla upgrade list (ticket #74). The catalogue parser skips comments.
        /// </summary>
        public IEnumerable<string> UpgradePrefabLines()
        {
            EntityManager manager = _world.EntityManager;
            PrefabSystem prefabSystem = PrefabSystem();
            EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<PlaceableNetData>());
            var lines = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                    for (int i = 0; i < entities.Length; i++)
                    {
                        PlaceableNetData placeable = manager.GetComponentData<PlaceableNetData>(entities[i]);
                        if ((placeable.m_PlacementFlags & PlacementFlags.IsUpgrade) == 0) continue;
                        PrefabBase prefab;
                        try { if (!prefabSystem.TryGetPrefab(entities[i], out prefab)) prefab = null!; }
                        catch (Exception) { prefab = null!; }
                        if (prefab == null || !RoadPrefabOriginInspector.Observe(prefab).DefaultEligible) continue;
                        lines.Add("# upgrade prefab=" + prefab.GetPrefabID() + "\tset=" + Flags(placeable.m_SetUpgradeFlags) + "\tunset=" + Flags(placeable.m_UnsetUpgradeFlags)
                            + "\tplacement=" + placeable.m_PlacementFlags);
                    }
            }
            finally { query.Dispose(); }
            return lines;
        }

        private static string Flags(CompositionFlags f) => "general:" + f.m_General + " left:" + f.m_Left + " right:" + f.m_Right;

        private PrefabSystem PrefabSystem() => _world.GetExistingSystemManaged<PrefabSystem>()
            ?? throw new InvalidOperationException("Current prefab registry is unavailable.");

        private static EntityQuery RoadPrefabQuery(EntityManager manager) => manager.CreateEntityQuery(
            ComponentType.ReadOnly<PrefabData>(),
            ComponentType.ReadOnly<NetData>(),
            ComponentType.ReadOnly<PlaceableNetData>(),
            ComponentType.ReadOnly<RoadData>(),
            ComponentType.ReadOnly<NetGeometryData>());

        private RoadType? Describe(Entity entity, PrefabBase prefab)
        {
            EntityManager manager = _world.EntityManager;
            RoadData road = manager.GetComponentData<RoadData>(entity);
            NetGeometryData geometry = manager.GetComponentData<NetGeometryData>(entity);
            PlaceableNetData placeable = manager.GetComponentData<PlaceableNetData>(entity);
            if (!(geometry.m_DefaultWidth > 0f) || float.IsInfinity(geometry.m_DefaultWidth)) return null;
            bool upgrade = (placeable.m_PlacementFlags & (PlacementFlags.IsUpgrade | PlacementFlags.UpgradeOnly)) != 0;
            Game.Prefabs.RoadFlags direction = road.m_Flags & (Game.Prefabs.RoadFlags.DefaultIsForward | Game.Prefabs.RoadFlags.DefaultIsBackward);
            bool oneWay = ((direction & Game.Prefabs.RoadFlags.DefaultIsForward) != 0) ^ ((direction & Game.Prefabs.RoadFlags.DefaultIsBackward) != 0);
            bool requireElevated = (geometry.m_Flags & GeometryFlags.RequireElevated) != 0;
            bool onGround = !requireElevated && placeable.m_ElevationRange.min <= 0f && placeable.m_ElevationRange.max >= 0f;
            // NetGeometryData.m_EdgeLengthRange.min (Colossal.Mathematics.Bounds1), set by the
            // game's NetInitializeSystem; zero for ordinary roads, positive for fixed-length bridges.
            // Exported as the game has it; Core's clean-up never goes below its own physical floor
            // (RoadsCleanup.MinimumEdgeLengthFloorMeters), so 0 does not mean "any length".
            float minEdge = geometry.m_EdgeLengthRange.min;
            bool known = TryCountDefaultCompositionLanes(entity, out LaneCounts lanes);
            int? Known(int n) => known ? (int?)n : null;
            return new RoadType(
                prefab.GetPrefabID().ToString(),
                geometry.m_DefaultWidth,
                known && lanes.TwoWay == 0 ? (int?)lanes.Forward : null,
                known && lanes.TwoWay == 0 ? (int?)lanes.Backward : null,
                oneWay,
                (road.m_Flags & Game.Prefabs.RoadFlags.UseHighwayRules) != 0,
                onGround,
                upgrade,
                Known(lanes.Bus), Known(lanes.Tram), Known(lanes.Bike), Known(lanes.Parking),
                minEdge >= 0f && !float.IsInfinity(minEdge) ? (double?)minEdge : null,
                Range(geometry.m_DefaultHeightRange), Range(geometry.m_ElevatedHeightRange),
                // A road offers tram tracks when a section of it takes the primary track on a side
                // (NetInitializeSystem gathers the sections' side flags into NetData.m_SideFlagMask).
                (manager.GetComponentData<NetData>(entity).m_SideFlagMask & CompositionFlags.Side.PrimaryTrack) != 0,
                // The road upgrades it takes, by the same masks (ticket #74).
                RoadUpgradeFlags.Accepted(manager.GetComponentData<NetData>(entity)),
                // Ticket #93: the default composition's node offset, for Core's invalid-shape model.
                TryDefaultNodeOffset(manager, entity, out float nodeOffset) ? (double?)nodeOffset : null,
                geometry.m_MaxSlopeSteepness);
        }

        /// <summary>
        /// The node offset of a net prefab's default composition: the largest NetPieceData.m_NodeOffset
        /// of its pieces, as the game's NetCompositionHelpers gathers it into NetCompositionData. False
        /// when any native element the game would index is absent.
        /// </summary>
        internal static bool TryDefaultNodeOffset(EntityManager manager, Entity netPrefab, out float nodeOffset)
        {
            float found = 0f;
            bool known = VisitDefaultCompositionPieces(manager, netPrefab, (piece, sectionInverts) =>
            {
                if (!manager.HasComponent<NetPieceData>(piece)) return false;
                found = Math.Max(found, manager.GetComponentData<NetPieceData>(piece).m_NodeOffset);
                return true;
            });
            nodeOffset = found;
            return known && !float.IsNaN(found) && !float.IsInfinity(found);
        }

        // NetGeometryData.m_DefaultHeightRange / m_ElevatedHeightRange (Colossal.Mathematics.Bounds1),
        // set by NetInitializeSystem from the default and elevated compositions; an empty or
        // non-finite range is unknown.
        private static HeightRange? Range(Colossal.Mathematics.Bounds1 range) =>
            float.IsNaN(range.min) || float.IsNaN(range.max) || float.IsInfinity(range.min) || float.IsInfinity(range.max) || range.min > range.max
                ? (HeightRange?)null : new HeightRange(range.min, range.max);

        // Replicates current NetInitializeSystem's prefab default composition:
        // NetCompositionHelpers.GetCompositionPieces with default(CompositionFlags), then the
        // AddCompositionLanes direction rule (Invert when section Invert != FlipLanes, or when the
        // lane/extra flags carry Invert; Twoway lanes serve both directions). Counts the lanes of
        // the road as placed, without upgrades. Any native element the game would index but which
        // is absent, or an unbounded sub-section chain, leaves every count unknown.
        private bool TryCountDefaultCompositionLanes(Entity netPrefab, out LaneCounts counts)
        {
            EntityManager manager = _world.EntityManager;
            LaneCounts found = default;
            bool known = VisitDefaultCompositionLanes(manager, netPrefab, (lane, flags, sectionInverts) =>
            {
                // Every road lists stopping spots as parking lanes; only those with slots
                // (not Virtual: NetInitializeSystem marks a lane whose slot width is 0) for
                // cars of everyone (not PublicOnly) are kerbside parking.
                if (manager.HasComponent<ParkingLaneData>(lane))
                {
                    if ((flags & (LaneFlags.Virtual | LaneFlags.PublicOnly)) == 0
                        && (manager.GetComponentData<ParkingLaneData>(lane).m_RoadTypes & RoadTypes.Car) != 0) found.Parking++;
                    return;
                }
                if (manager.HasComponent<TrackLaneData>(lane) && (manager.GetComponentData<TrackLaneData>(lane).m_TrackTypes & TrackTypes.Tram) != 0) found.Tram++;
                if (manager.HasComponent<TrackLaneData>(lane))
                {
                    if ((flags & LaneFlags.Twoway) != 0) found.TrackTwoWay++;
                    else if (sectionInverts || (flags & LaneFlags.Invert) != 0) found.TrackBackward++;
                    else found.TrackForward++;
                }
                if ((flags & LaneFlags.BicyclesOnly) != 0) { found.Bike++; return; }
                if (!manager.HasComponent<CarLaneData>(lane) || (manager.GetComponentData<CarLaneData>(lane).m_RoadTypes & RoadTypes.Car) == 0) return;
                if ((flags & LaneFlags.PublicOnly) != 0) { found.Bus++; return; }
                if ((flags & LaneFlags.Twoway) != 0) found.TwoWay++;
                else if (sectionInverts || (flags & LaneFlags.Invert) != 0) found.Backward++;
                else found.Forward++;
            });
            counts = found;
            return known;
        }

        /// <summary>
        /// Visits every lane of a net prefab's default composition (shared with the path inspector):
        /// the lane prefab, its flags with the piece's extra flags, and whether its section runs
        /// inverted. False when any native element the game would index is absent.
        /// </summary>
        internal static bool VisitDefaultCompositionLanes(EntityManager manager, Entity netPrefab, Action<Entity, LaneFlags, bool> visit) =>
            VisitDefaultCompositionPieces(manager, netPrefab, (piece, sectionInverts) =>
            {
                if (!manager.HasBuffer<NetPieceLane>(piece)) return true;
                DynamicBuffer<NetPieceLane> pieceLanes = manager.GetBuffer<NetPieceLane>(piece, true);
                for (int l = 0; l < pieceLanes.Length; l++)
                {
                    NetPieceLane pieceLane = pieceLanes[l];
                    Entity lane = pieceLane.m_Lane;
                    if (!manager.Exists(lane) || !manager.HasComponent<NetLaneData>(lane)) return false;
                    visit(lane, manager.GetComponentData<NetLaneData>(lane).m_Flags | pieceLane.m_ExtraFlags, sectionInverts);
                }
                return true;
            });

        /// <summary>
        /// Visits every piece prefab of a net prefab's default composition and whether its section
        /// runs inverted; the visitor returns false for a missing native element. False when any
        /// native element the game would index is absent.
        /// </summary>
        private static bool VisitDefaultCompositionPieces(EntityManager manager, Entity netPrefab, Func<Entity, bool, bool> visit)
        {
            if (!manager.HasBuffer<NetGeometrySection>(netPrefab)) return false;
            DynamicBuffer<NetGeometrySection> sections = manager.GetBuffer<NetGeometrySection>(netPrefab, true);
            for (int i = 0; i < sections.Length; i++)
            {
                NetGeometrySection section = sections[i];
                if (!IsEmpty(section.m_CompositionAll) || !IsEmpty(section.m_CompositionAny)) continue;
                NetSectionFlags sectionFlags = section.m_Flags;
                Entity current = section.m_Section;
                for (int depth = 0; ; depth++)
                {
                    if (depth > MaximumSubSectionDepth || !manager.Exists(current) || !manager.HasBuffer<NetSubSection>(current)) return false;
                    DynamicBuffer<NetSubSection> subSections = manager.GetBuffer<NetSubSection>(current, true);
                    int selected = -1;
                    for (int j = 0; j < subSections.Length && selected < 0; j++) if (DefaultCompositionSelects(subSections[j], sectionFlags)) selected = j;
                    if (selected < 0) break;
                    current = subSections[selected].m_SubSection;
                }
                if (!manager.HasBuffer<NetSectionPiece>(current)) return false;
                DynamicBuffer<NetSectionPiece> pieces = manager.GetBuffer<NetSectionPiece>(current, true);
                bool sectionInverts = ((sectionFlags & NetSectionFlags.Invert) != 0) != ((sectionFlags & NetSectionFlags.FlipLanes) != 0);
                for (int k = 0; k < pieces.Length; k++)
                {
                    NetSectionPiece piece = pieces[k];
                    if (!DefaultCompositionSelects(piece, sectionFlags) || !manager.Exists(piece.m_Piece)) continue;
                    if (!visit(piece.m_Piece, sectionInverts)) return false;
                }
            }
            return true;
        }
        private const int MaximumSubSectionDepth = 64;

        // NetCompositionHelpers.TestSubSectionFlags / TestPieceFlags evaluated at default(CompositionFlags).
        private static bool DefaultCompositionSelects(NetSubSection item, NetSectionFlags sectionFlags)
            => DefaultCompositionSelects(item.m_CompositionAll, item.m_CompositionAny, item.m_SectionAll, item.m_SectionAny, item.m_SectionNone, sectionFlags);
        private static bool DefaultCompositionSelects(NetSectionPiece item, NetSectionFlags sectionFlags)
            => DefaultCompositionSelects(item.m_CompositionAll, item.m_CompositionAny, item.m_SectionAll, item.m_SectionAny, item.m_SectionNone, sectionFlags);
        private static bool DefaultCompositionSelects(CompositionFlags all, CompositionFlags any, NetSectionFlags sectionAll, NetSectionFlags sectionAny, NetSectionFlags sectionNone, NetSectionFlags sectionFlags)
        {
            if (!IsEmpty(all) || ((sectionAll | sectionNone) & sectionFlags) != sectionAll) return false;
            if (IsEmpty(any) && sectionAny == 0) return true;
            return (sectionAny & sectionFlags) != 0;
        }
        private static bool IsEmpty(CompositionFlags value) => value.m_General == 0 && value.m_Left == 0 && value.m_Right == 0;

        private struct LaneCounts
        {
            public int Forward;
            public int Backward;
            public int TwoWay;
            public int Bus;
            public int Tram;
            public int Bike;
            public int Parking;
            public int TrackForward;
            public int TrackBackward;
            public int TrackTwoWay;
        }
    }
}
