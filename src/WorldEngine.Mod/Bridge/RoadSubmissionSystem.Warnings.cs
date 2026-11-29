using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    public sealed partial class RoadSubmissionSystem
    {
        internal sealed class RoadWarningSnapshot
        {
            public RoadWarningSnapshot(HashSet<Entity> before, RoadSubmission[] applied, Dictionary<Entity, string> known, string file,
                RoadsPlan plan, RoadRefusal[] refused)
            {
                Before = before; Applied = applied; Known = known; File = file;
                Plan = plan; Refused = refused;
            }

            public readonly HashSet<Entity> Before;
            public readonly RoadSubmission[] Applied;
            public readonly Dictionary<Entity, string> Known;
            public readonly string File;
            public readonly RoadsPlan Plan;
            public readonly RoadRefusal[] Refused;
        }

        private RoadWarningSnapshot? _roadWarningSnapshot;
        private (IReadOnlyList<RoadSubmission> Submissions, Dictionary<Entity, string> Known, RoadRefusal[] Refused)? _trackWarningSnapshot;
        private const string EmptyTrackWarningDetails = "\t\t\t\t\t";

        internal RoadWarningSnapshot? TakeRoadWarningSnapshot()
        {
            RoadWarningSnapshot? snapshot = _roadWarningSnapshot;
            _roadWarningSnapshot = null;
            return snapshot;
        }

        // Icons from ConnectionWarningSystem are frequently owned by an edge lane. Read the
        // committed network after Paths and upgrades can split or replace the original edges.
        /// <summary>The report notes on the game's road notification icons; the table goes to <paramref name="folder"/>, or nowhere when it is null.</summary>
        internal IReadOnlyList<string> ExportRoadWarnings(RoadWarningSnapshot snapshot, string? folder, double mapSize)
        {
            var roads = new HashSet<Entity>();
            var standaloneTracks = new HashSet<Entity>();
            using (NativeArray<Entity> edges = _edges.ToEntityArray(Allocator.Temp))
                foreach (Entity e in edges)
                    if (!snapshot.Before.Contains(e) && EntityManager.HasComponent<PrefabRef>(e))
                    {
                        Entity prefab = PrefabOf(e);
                        if (EntityManager.HasComponent<RoadData>(prefab)) roads.Add(e);
                        else if (EntityManager.HasComponent<TrackData>(prefab)) standaloneTracks.Add(e);
                    }

            PrefabSystem prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            var names = new Dictionary<Entity, string>();
            var lines = new List<string>();
            var notes = new List<(Entity Prefab, Entity Junction, Entity Edge, string Cause)>();
            int standaloneTrackWarnings = 0;
            var diagnosis = new Lazy<RoadWarningPlan>(() => new RoadWarningPlan(snapshot.Plan, snapshot.Refused));
            var knownNames = new Dictionary<Entity, string>();
            TrafficConfigurationData traffic = Configuration<TrafficConfigurationData>();
            Name(traffic.m_DeadEndNotification, "a road lane with no connection");
            Name(traffic.m_TrackConnectionNotification, "a track lane with no connection");
            Name(traffic.m_BottleneckNotification, "a traffic bottleneck");
            Name(traffic.m_CarConnectionNotification, "a missing car connection");
            Name(traffic.m_PedestrianConnectionNotification, "a missing pedestrian connection");
            Name(traffic.m_RoadConnectionNotification, "a missing road connection");
            Name(traffic.m_BicycleConnectionNotification, "a missing bicycle connection");
            Name(traffic.m_TrainConnectionNotification, "a missing train connection");
            Name(traffic.m_ShipConnectionNotification, "a missing ship connection");
            WaterPipeParameterData water = Configuration<WaterPipeParameterData>();
            Name(water.m_WaterPipeNotConnectedNotification, "a disconnected water pipe");
            Name(water.m_SewagePipeNotConnectedNotification, "a disconnected sewage pipe");
            ElectricityParameterData power = Configuration<ElectricityParameterData>();
            Name(power.m_LowVoltageNotConnectedPrefab, "a disconnected low-voltage network");
            Name(power.m_HighVoltageNotConnectedPrefab, "a disconnected high-voltage network");
            Name(power.m_BottleneckNotificationPrefab, "an electricity bottleneck");

            var appliedByType = snapshot.Applied.ToLookup(s => s.PrefabId, StringComparer.Ordinal);
            var tracks = _trackWarningSnapshot;
            var trackPlans = new Lazy<ILookup<string, RoadSubmission>>(() => (tracks?.Submissions ?? Array.Empty<RoadSubmission>())
                .ToLookup(s => s.PrefabId, StringComparer.Ordinal));
            var matchers = new Dictionary<string, BuiltEdgeMatcher>(StringComparer.Ordinal);
            var edgeInfo = new Dictionary<Entity, (string[] Pieces, string Prefab, string Direction)>();
            var trackJunctions = new Dictionary<Entity, string>();
            using (NativeArray<Entity> icons = _icons.ToEntityArray(Allocator.Temp))
                foreach (Entity icon in icons)
                {
                    if (!Live(icon) || EntityManager.HasComponent<Hidden>(icon)) continue;
                    Entity owner = EntityManager.GetComponentData<Owner>(icon).m_Owner;
                    if (!Live(owner) || !ActiveIcon(owner, icon)) continue;
                    bool isLane = EntityManager.HasComponent<Lane>(owner) && EntityManager.HasComponent<Owner>(owner);
                    Entity road = isLane ? EntityManager.GetComponentData<Owner>(owner).m_Owner : owner;
                    if (!Live(road)) continue;
                    bool isNode = EntityManager.HasComponent<Node>(road);
                    Entity prefab = PrefabOf(icon);
                    bool track = prefab == traffic.m_TrackConnectionNotification;
                    bool standalone = track && standaloneTracks.Contains(road);
                    if (!standalone && (isNode ? !Arms(road).Any(roads.Contains) : !roads.Contains(road))) continue;

                    Icon data = EntityManager.GetComponentData<Icon>(icon);
                    bool laneStarts = (data.m_Flags & IconFlags.SecondaryLocation) == 0;
                    Edge edge = isNode ? default : EntityManager.GetComponentData<Edge>(road);
                    Entity junction = isNode ? road : Entity.Null;
                    if (isLane && !isNode && EntityManager.HasComponent<EdgeLane>(owner)
                        && (prefab == traffic.m_DeadEndNotification || track))
                    {
                        float2 ends = EntityManager.GetComponentData<EdgeLane>(owner).m_EdgeDelta;
                        float at = laneStarts ? ends.x : ends.y;
                        if (at == 0f) junction = edge.m_Start;
                        if (at == 1f) junction = edge.m_End;
                    }
                    Entity[] context = junction != Entity.Null ? Arms(junction).Distinct().ToArray()
                        : Arms(edge.m_Start).Concat(Arms(edge.m_End)).Append(road).Distinct().ToArray();
                    string cause = standalone ? "a standalone track lane has no connection" : string.Empty;
                    string laneTypes = string.Empty;
                    if (standalone && isLane && LaneType(owner, track: true) is { } trackType)
                        laneTypes = ((TrackTypes)trackType).ToString();
                    else if (isLane && !isNode && junction != Entity.Null && (track || prefab == traffic.m_DeadEndNotification)
                        && LaneType(owner, track) is { } required)
                    {
                        laneTypes = track ? ((TrackTypes)required).ToString() : ((RoadTypes)required).ToString();
                        int opposite = 0, sameDirection = 0, incompatible = 0, ownerLaneEnds = 0;
                        foreach (Entity arm in context)
                        {
                            if (!EntityManager.HasBuffer<Game.Net.SubLane>(arm)) continue;
                            Edge connected = EntityManager.GetComponentData<Edge>(arm);
                            if (connected.m_Start != junction && connected.m_End != junction) continue;
                            float at = connected.m_Start == junction ? 0f : 1f;
                            foreach (Game.Net.SubLane item in EntityManager.GetBuffer<Game.Net.SubLane>(arm, true))
                            {
                                Entity lane = item.m_SubLane;
                                if (!Live(lane) || !EntityManager.HasComponent<EdgeLane>(lane) || LaneType(lane, track) is not { } available) continue;
                                float2 ends = EntityManager.GetComponentData<EdgeLane>(lane).m_EdgeDelta;
                                bool twoWay = track ? (EntityManager.GetComponentData<Game.Net.TrackLane>(lane).m_Flags & TrackLaneFlags.Twoway) != 0
                                    : (EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags & CarLaneFlags.Twoway) != 0;
                                bool toward = ends.y == at || (twoWay && ends.x == at);
                                bool away = ends.x == at || (twoWay && ends.y == at);
                                if (arm == road)
                                {
                                    if (available == required && (laneStarts ? away : toward)) ownerLaneEnds++;
                                    continue;
                                }
                                if (laneStarts ? toward : away)
                                {
                                    int shared = available & required;
                                    int mask = track ? ~0 : ~(int)RoadTypes.Bicycle;
                                    if ((track || shared != 0) && (shared & mask) == (required & mask)) opposite++;
                                    else incompatible++;
                                }
                                else if (laneStarts ? away : toward) sameDirection++;
                            }
                        }
                        float3 position = EntityManager.GetComponentData<Node>(junction).m_Position;
                        cause = diagnosis.Value.Cause(Describe(road).Pieces, new RoadPoint(position.x, position.z), laneStarts, track,
                            opposite, sameDirection, incompatible, !snapshot.Known.ContainsKey(road), mapSize, context.Length == 2 ? ownerLaneEnds : 0);
                    }
                    if (standalone) standaloneTrackWarnings++;
                    else notes.Add((prefab, junction, road, cause));
                    string ownerKind = standalone ? (isLane ? "standalone track lane" : "standalone track edge")
                        : isNode ? (isLane ? "node lane" : "node") : (isLane ? "edge lane" : "edge");
                    lines.Add(string.Join("\t", PrefabName(prefab), PlacementError(prefab), data.m_ClusterLayer.ToString(),
                        data.m_Priority.ToString(), Id(icon), Id(owner), ownerKind,
                        isNode ? string.Empty : Id(road), Id(junction), WarningPoint(data.m_Location),
                        string.Join(";", context.SelectMany(e => Describe(e).Pieces).Distinct(StringComparer.Ordinal)),
                        string.Join(";", context.Select(e =>
                        {
                            var info = Describe(e);
                            Edge arm = EntityManager.GetComponentData<Edge>(e);
                            return Id(e) + "|" + info.Prefab + "|" + Id(arm.m_Start) + ">" + Id(arm.m_End)
                                + "|" + info.Direction + "|" + string.Join(",", info.Pieces);
                        })), laneTypes, isLane && junction != Entity.Null ? (laneStarts ? "start" : "end") : string.Empty, cause,
                        standalone ? DescribeTrackJunction(junction, context) : EmptyTrackWarningDetails));
                }

            // Only formatted values leave the game thread.
            if (folder != null) _ = Task.Run(() => WriteRoadWarnings(folder, snapshot.File, lines));
            var summary = notes.GroupBy(n => n.Prefab).OrderBy(g => PrefabName(g.Key), StringComparer.Ordinal).Select(g =>
            {
                int junctions = g.Where(n => n.Junction != Entity.Null).Select(n => n.Junction).Distinct().Count();
                int edges = g.Where(n => n.Junction == Entity.Null).Select(n => n.Edge).Distinct().Count();
                string error = PlacementError(g.Key);
                string name = knownNames.TryGetValue(g.Key, out string word) ? word
                    : error.Length > 0 ? "a placement warning for " + error : PrefabName(g.Key);
                string subject = junctions > 0 ? junctions + (junctions == 1 ? " road junction" : " road junctions")
                    : edges + (edges == 1 ? " road edge" : " road edges");
                return subject + " where the game shows " + name
                    + (junctions > 0 && edges > 0 ? ", also on " + edges + " other road edges" : string.Empty)
                    + " (" + g.Count() + (g.Count() == 1 ? " icon)" : " icons)");
            }).ToList();
            if (standaloneTracks.Count > 0)
                summary.Add(standaloneTrackWarnings + " Track Not Connected icons on standalone track.");
            foreach (var types in notes.Where(n => n.Cause.Length != 0).GroupBy(n => n.Prefab).OrderBy(g => PrefabName(g.Key), StringComparer.Ordinal))
                foreach (var cause in types.GroupBy(n => n.Cause).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
                    summary.Add(cause.Count() + " " + PrefabName(types.Key) + " " + (cause.Count() == 1 ? "icon" : "icons") + " where " + cause.Key + ".");
            if (summary.Count == 0) summary.Add("The game showed no notification icons on the imported roads.");
            summary.Add("Road notification details are in " + snapshot.File + ".");
            return summary;

            void Name(Entity e, string label) { if (e != Entity.Null) knownNames[e] = label; }
            Entity PrefabOf(Entity e) => EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
            int? LaneType(Entity lane, bool track)
            {
                if (!EntityManager.HasComponent<PrefabRef>(lane)) return null;
                Entity type = PrefabOf(lane);
                if (track)
                    return EntityManager.HasComponent<Game.Net.TrackLane>(lane) && EntityManager.HasComponent<TrackLaneData>(type)
                        ? (int)EntityManager.GetComponentData<TrackLaneData>(type).m_TrackTypes : (int?)null;
                return EntityManager.HasComponent<Game.Net.CarLane>(lane) && !EntityManager.HasComponent<SlaveLane>(lane)
                    && EntityManager.HasComponent<CarLaneData>(type) ? (int)EntityManager.GetComponentData<CarLaneData>(type).m_RoadTypes : (int?)null;
            }
            string PlacementError(Entity prefab) => EntityManager.HasComponent<ToolErrorData>(prefab)
                ? Words(EntityManager.GetComponentData<ToolErrorData>(prefab).m_Error.ToString()) : string.Empty;
            bool Live(Entity e) => EntityManager.Exists(e) && !EntityManager.HasComponent<Deleted>(e) && !EntityManager.HasComponent<Temp>(e);
            bool ActiveIcon(Entity owner, Entity icon)
            {
                // The game removes the buffer reference before the icon finishes its fade-out.
                if (!EntityManager.HasBuffer<IconElement>(owner)) return false;
                foreach (IconElement item in EntityManager.GetBuffer<IconElement>(owner, true))
                    if (item.m_Icon == icon) return true;
                return false;
            }

            IEnumerable<Entity> Arms(Entity node)
            {
                if (!Live(node) || !EntityManager.HasBuffer<ConnectedEdge>(node)) yield break;
                foreach (ConnectedEdge item in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                    if (Live(item.m_Edge) && EntityManager.HasComponent<Edge>(item.m_Edge)) yield return item.m_Edge;
            }

            string PrefabName(Entity prefab)
            {
                if (!names.TryGetValue(prefab, out string name))
                    names.Add(prefab, name = prefab != Entity.Null && prefabs.TryGetPrefab(prefab, out PrefabBase data) && data != null
                        ? Clean(data.name) : Id(prefab));
                return name;
            }

            string DescribeTrackJunction(Entity junction, Entity[] context)
            {
                if (junction == Entity.Null) return EmptyTrackWarningDetails;
                if (trackJunctions.TryGetValue(junction, out string saved)) return saved;
                float3 at = EntityManager.GetComponentData<Node>(junction).m_Position;
                bool sharesRoadEnd = false;
                var descriptions = new List<string>(context.Length);
                foreach (Entity arm in context)
                {
                    Entity prefab = EntityManager.HasComponent<PrefabRef>(arm) ? PrefabOf(arm) : Entity.Null;
                    bool road = EntityManager.HasComponent<RoadData>(prefab);
                    bool track = EntityManager.HasComponent<TrackData>(prefab);
                    string kind = road ? "road" : track ? "standalone track" : EntityManager.HasComponent<PathwayData>(prefab) ? "path" : "other net";
                    Edge edge = EntityManager.GetComponentData<Edge>(arm);
                    float? endpoint = edge.m_Start == junction ? 0f : edge.m_End == junction ? 1f : (float?)null;
                    sharesRoadEnd |= road && endpoint.HasValue;
                    string relation = endpoint == 0f ? "start" : endpoint == 1f ? "end" : "interior";
                    float2 height = EntityManager.HasComponent<Elevation>(arm) ? EntityManager.GetComponentData<Elevation>(arm).m_Elevation : float2.zero;
                    string[] pieces = Describe(arm).Pieces;
                    string match = pieces.Length == 0 ? string.Empty : snapshot.Known.ContainsKey(arm) ? "endpoints" : "curve";
                    if (track && tracks is { } observed)
                    {
                        if (observed.Known.TryGetValue(arm, out string id))
                        {
                            pieces = new[] { id };
                            match = "endpoints";
                        }
                        else if (standaloneTracks.Contains(arm))
                        {
                            pieces = MatchWarningPieces(arm, prefab, trackPlans.Value);
                            if (pieces.Length != 0) match = "curve";
                        }
                    }
                    // Keep prefab capability separate from the actual lanes that reach this node.
                    descriptions.Add(string.Join("|", Id(arm), kind, PrefabName(prefab), relation,
                        track ? EntityManager.GetComponentData<TrackData>(prefab).m_TrackType.ToString() : string.Empty,
                        WarningNumber(height.x) + "," + WarningNumber(height.y), match, string.Join(",", pieces), TrackEnds(arm, endpoint)));
                }

                var links = new List<string>();
                if (EntityManager.HasBuffer<Game.Net.SubLane>(junction))
                    foreach (Game.Net.SubLane item in EntityManager.GetBuffer<Game.Net.SubLane>(junction, true))
                    {
                        Entity lane = item.m_SubLane;
                        if (!Live(lane) || !EntityManager.HasComponent<Lane>(lane) || !EntityManager.HasComponent<PrefabRef>(lane)
                            || !EntityManager.HasComponent<TrackLaneData>(PrefabOf(lane))) continue;
                        var mask = EntityManager.GetComponentData<TrackLaneData>(PrefabOf(lane)).m_TrackTypes;
                        string flags = EntityManager.HasComponent<Game.Net.TrackLane>(lane)
                            ? EntityManager.GetComponentData<Game.Net.TrackLane>(lane).m_Flags.ToString() : string.Empty;
                        Lane path = EntityManager.GetComponentData<Lane>(lane);
                        links.Add(Id(lane) + "|" + mask + "|" + flags + "|" + WarningPath(path.m_StartNode) + ">" + WarningPath(path.m_EndNode));
                    }
                var refusedEnds = new List<string>();
                if (tracks is { } rail)
                    foreach (RoadRefusal refusal in rail.Refused)
                    {
                        RoadSubmission piece = refusal.Submission;
                        double distance = Math.Min(DistanceToEnd(piece.Start), DistanceToEnd(piece.End));
                        if (distance <= BuiltEdgeMatcher.MatchMetres)
                            refusedEnds.Add(string.Join("|", piece.Planned.PieceId, piece.PrefabId, piece.Level.ToString(CultureInfo.InvariantCulture),
                                distance.ToString("0.00", CultureInfo.InvariantCulture), Clean(refusal.Reason).Replace('|', '/').Replace(';', ',')));
                    }
                saved = string.Join("\t", WarningPoint(at), context.Length.ToString(CultureInfo.InvariantCulture), sharesRoadEnd ? "yes" : "no",
                    string.Join(";", descriptions), string.Join(";", links), string.Join(";", refusedEnds.Distinct(StringComparer.Ordinal)));
                trackJunctions.Add(junction, saved);
                return saved;

                double DistanceToEnd(RoadPoint p) => Math.Sqrt((p.X - at.x) * (p.X - at.x) + (p.Z - at.z) * (p.Z - at.z));
            }

            string TrackEnds(Entity arm, float? endpoint)
            {
                if (!EntityManager.HasBuffer<Game.Net.SubLane>(arm)) return string.Empty;
                var endsAtNode = new List<string>();
                foreach (Game.Net.SubLane item in EntityManager.GetBuffer<Game.Net.SubLane>(arm, true))
                {
                    Entity lane = item.m_SubLane;
                    if (!Live(lane) || !EntityManager.HasComponent<Lane>(lane) || !EntityManager.HasComponent<EdgeLane>(lane)
                        || LaneType(lane, track: true) is not { } type) continue;
                    float2 ends = EntityManager.GetComponentData<EdgeLane>(lane).m_EdgeDelta;
                    if (endpoint.HasValue && ends.x != endpoint.Value && ends.y != endpoint.Value) continue;
                    TrackLaneFlags flags = EntityManager.GetComponentData<Game.Net.TrackLane>(lane).m_Flags;
                    string direction = !endpoint.HasValue ? "interior" : (flags & TrackLaneFlags.Twoway) != 0 ? "both" : ends.y == endpoint.Value ? "in" : "out";
                    Lane path = EntityManager.GetComponentData<Lane>(lane);
                    endsAtNode.Add(string.Join("~", Id(lane), ((TrackTypes)type).ToString(), direction, flags.ToString(),
                        WarningNumber(ends.x) + "," + WarningNumber(ends.y), WarningPath(path.m_StartNode) + ">" + WarningPath(path.m_EndNode)));
                }
                return string.Join("/", endsAtNode);
            }

            (string[] Pieces, string Prefab, string Direction) Describe(Entity e)
            {
                if (edgeInfo.TryGetValue(e, out var known)) return known;
                Entity prefab = EntityManager.HasComponent<PrefabRef>(e) ? PrefabOf(e) : Entity.Null;
                string[] pieces = Array.Empty<string>();
                if (snapshot.Known.TryGetValue(e, out string piece)) pieces = new[] { piece };
                else if (roads.Contains(e)) pieces = MatchWarningPieces(e, prefab, appliedByType);
                bool forward = false, backward = false;
                if (EntityManager.HasBuffer<Game.Net.SubLane>(e))
                    foreach (Game.Net.SubLane item in EntityManager.GetBuffer<Game.Net.SubLane>(e, true))
                    {
                        Entity lane = item.m_SubLane;
                        if (!Live(lane) || !EntityManager.HasComponent<Game.Net.CarLane>(lane) || !EntityManager.HasComponent<EdgeLane>(lane)
                            || EntityManager.HasComponent<SlaveLane>(lane) || !EntityManager.HasComponent<PrefabRef>(lane)) continue;
                        Entity type = PrefabOf(lane);
                        if (!EntityManager.HasComponent<CarLaneData>(type)
                            || (EntityManager.GetComponentData<CarLaneData>(type).m_RoadTypes & RoadTypes.Car) == 0) continue;
                        float2 ends = EntityManager.GetComponentData<EdgeLane>(lane).m_EdgeDelta;
                        bool twoWay = (EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags & CarLaneFlags.Twoway) != 0;
                        forward |= twoWay || ends.y > ends.x;
                        backward |= twoWay || ends.x > ends.y;
                    }
                known = (pieces, PrefabName(prefab), forward ? backward ? "both" : "start-to-end" : backward ? "end-to-start" : "no car lanes read");
                edgeInfo.Add(e, known);
                return known;
            }

            string[] MatchWarningPieces(Entity edge, Entity prefab, ILookup<string, RoadSubmission> submissions)
            {
                if (prefab == Entity.Null || !prefabs.TryGetPrefab(prefab, out PrefabBase data) || !EntityManager.HasComponent<Curve>(edge))
                    return Array.Empty<string>();
                string id = data.GetPrefabID().ToString();
                if (!matchers.TryGetValue(id, out BuiltEdgeMatcher matcher))
                    matchers.Add(id, matcher = new BuiltEdgeMatcher(submissions[id].ToArray()));
                Curve curve = EntityManager.GetComponentData<Curve>(edge);
                int count = Math.Max(4, Math.Min(128, (int)Math.Ceiling(curve.m_Length / 4f)));
                var points = new RoadPoint[count + 1];
                for (int i = 0; i <= count; i++)
                {
                    float3 p = MathUtils.Position(curve.m_Bezier, i / (float)count);
                    points[i] = new RoadPoint(p.x, p.z);
                }
                return matcher.Match(points).Select(m => m.Submission.Planned.PieceId).Distinct(StringComparer.Ordinal).ToArray();
            }
        }

        private T Configuration<T>() where T : unmanaged, IComponentData
        {
            EntityQuery query = GetEntityQuery(ComponentType.ReadOnly<T>());
            return query.CalculateEntityCount() == 1 ? EntityManager.GetComponentData<T>(query.GetSingletonEntity()) : default;
        }

        private static void WriteRoadWarnings(string folder, string file, List<string> lines)
        {
            try
            {
                Directory.CreateDirectory(folder);
                using var writer = new StreamWriter(Path.Combine(folder, file), false, new UTF8Encoding(false)) { NewLine = "\n" };
                writer.WriteLine("icon_prefab\tplacement_error\tcluster_layer\tpriority\ticon_entity\towner_entity\towner_kind\troad_edge\tjunction\tposition\tplanned_piece_ids\tedges_at_junction\tlane_types\tlane_end\tcause"
                    + "\tjunction_position\tjunction_edge_count\tjunction_shares_road_end\tjunction_arms_with_track_lanes\tgenerated_track_links\tnearby_refused_track_ends");
                foreach (string line in lines) writer.WriteLine(line);
                Import.ImportLog.Write("roads: " + lines.Count + " notification icons written to " + file);
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not write " + file + ": " + ex.Message); }
        }

        private static string Id(Entity e) => e == Entity.Null ? string.Empty : e.Index + ":" + e.Version;
        private static string WarningPoint(float3 p) => string.Format(CultureInfo.InvariantCulture, "{0:R},{1:R},{2:R}", p.x, p.y, p.z);
        private static string WarningNumber(float number) => number.ToString("R", CultureInfo.InvariantCulture);
        private static string WarningPath(Game.Pathfind.PathNode node) => node.GetOwnerIndex().ToString(CultureInfo.InvariantCulture) + ":"
            + node.GetLaneIndex().ToString(CultureInfo.InvariantCulture) + ":" + WarningNumber(node.GetCurvePos()) + (node.IsSecondary() ? ":secondary" : string.Empty);
    }
}
