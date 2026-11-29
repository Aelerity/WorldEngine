using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    public sealed partial class RoadSubmissionSystem
    {
        private const string BuiltEdgesHeader = "entity_index\tentity_version\tprefab\tprefab_id\tplanned_piece\tcurve_a\tcurve_b\tcurve_c\tcurve_d\tlength_m"
            + "\tstart_node\tstart_position\tstart_degree\tend_node\tend_position\tend_degree\televation"
            + "\tedge_start_left\tedge_start_right\tedge_start_lengths\tedge_end_left\tedge_end_right\tedge_end_lengths"
            + "\tplacement_pass\tstart_unjoined_edge\tend_unjoined_edge";

        private HashSet<Entity>? _edgesBeforeLayer;
        private IReadOnlyList<RoadSubmission>? _builtEdgePlan;

        private void RememberBuiltEdges(IReadOnlyList<RoadSubmission> plan)
        {
            if (PreserveRoadTopology) _roadWarningSnapshot = null;
            if (PreserveRoadTopology || _what == "rail") _trackWarningSnapshot = null;
            _edgesBeforeLayer = null;
            _builtEdgePlan = null;
            try
            {
                var before = new HashSet<Entity>();
                using (NativeArray<Entity> edges = _edges.ToEntityArray(Allocator.Temp))
                    foreach (Entity edge in edges) before.Add(edge);
                _edgesBeforeLayer = before;
                _builtEdgePlan = plan;
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not snapshot edges before " + _what + ": " + ex.Message); }
        }

        // ECS stays on the game thread, after the final tool output and geometry update. Only the
        // copied values go to the writer, so subsequent Layers never wait for the diagnostic file.
        private void ExportBuiltEdges()
        {
            if (_edgesBeforeLayer == null || _builtEdgePlan == null) return;
            try
            {
                var planned = new Dictionary<(Entity, Entity, Entity), (string Piece, string Pass)?>();
                if (PreserveRoadTopology)
                    foreach (RoadSubmission piece in _appliedPasses.Keys) Index(piece);
                else
                    foreach (RoadSubmission piece in _builtEdgePlan)
                    {
                        Index(piece);
                        foreach (RoadSubmission part in piece.RetryParts) Index(part);
                    }

                var nodes = new Dictionary<Entity, (float3? Position, int? Degree)>();
                var prefabs = new Dictionary<Entity, (bool InLayer, string Name, string Id)>();
                PrefabSystem prefabSystem = World.GetExistingSystemManaged<PrefabSystem>();
                var rows = new List<BuiltEdgeRow>();
                bool capped = false;
                using (NativeArray<Entity> edges = _edges.ToEntityArray(Allocator.Temp))
                    foreach (Entity entity in edges)
                    {
                        if (_edgesBeforeLayer.Contains(entity) || !EntityManager.HasComponent<Curve>(entity) || !EntityManager.HasComponent<PrefabRef>(entity)) continue;
                        Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                        if (!prefabs.TryGetValue(prefab, out var info))
                        {
                            bool road = EntityManager.HasComponent<RoadData>(prefab);
                            bool inLayer = _what == "paths" ? EntityManager.HasComponent<PathwayData>(prefab)
                                : _what == "rail" ? !road && EntityManager.HasComponent<TrackData>(prefab) : road;
                            info = inLayer && prefabSystem.TryGetPrefab(prefab, out PrefabBase p) && p != null
                                ? (true, Clean(p.name), Clean(p.GetPrefabID().ToString())) : (inLayer, string.Empty, string.Empty);
                            prefabs.Add(prefab, info);
                        }
                        if (!info.InLayer) continue;
                        if (rows.Count == MaxFlagRows)
                        {
                            capped = true;
                            if (!PreserveRoadTopology) break;
                        }

                        Edge edge = EntityManager.GetComponentData<Edge>(entity);
                        planned.TryGetValue(EdgeKey(edge.m_Start, edge.m_End, prefab), out var submitted);
                        rows.Add(new BuiltEdgeRow(entity, edge, info.Name, info.Id, submitted?.Piece, submitted?.Pass,
                            EntityManager.GetComponentData<Curve>(entity), ReadNode(edge.m_Start), ReadNode(edge.m_End),
                            EntityManager.HasComponent<Elevation>(entity) ? EntityManager.GetComponentData<Elevation>(entity).m_Elevation : (float2?)null,
                            EntityManager.HasComponent<EdgeGeometry>(entity) ? EntityManager.GetComponentData<EdgeGeometry>(entity) : (EdgeGeometry?)null));
                    }
                if (PreserveRoadTopology)
                {
                    int unjoined = CheckUnjoinedRoadEnds(rows);
                    UnjoinedRoadEnds = unjoined + " road ends on another road's interior without a junction";
                    Import.ImportLog.Write("roads: " + UnjoinedRoadEnds);
                }
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
                if (_roadPlan != null || _what == "rail")
                {
                    var known = rows.Where(row => !string.IsNullOrEmpty(row.PlannedPiece)).ToDictionary(row => row._entity, row => row.PlannedPiece!);
                    if (_roadPlan != null)
                        _roadWarningSnapshot = new RoadWarningSnapshot(_edgesBeforeLayer, _appliedPasses.Keys.ToArray(), known,
                            "road-warnings-" + stamp + "-roads.tsv", _roadPlan, _refusals.ToArray());
                    else
                        _trackWarningSnapshot = (_builtEdgePlan, known, _refusals.ToArray());
                }
                string? unjoinedNote = UnjoinedRoadEnds;
                if (capped && rows.Count > MaxFlagRows) rows.RemoveRange(MaxFlagRows, rows.Count - MaxFlagRows);
                string layer = _what;
                string folder = Path.Combine(UnityEngine.Application.persistentDataPath, "WorldEngine", "reports");
                string file = "built-roads-" + stamp + "-" + layer + ".tsv";
                if (_diagnosticTables) _ = Task.Run(() => WriteBuiltEdges(folder, file, layer, rows, capped, unjoinedNote));

                // ResolveNodes has already associated submitted endpoints with game nodes. An edge
                // split or merged later may have a different pair, or match more than one piece.
                void Index(RoadSubmission piece)
                {
                    Entity start = KnownNode(piece.StartEndpoint), end = KnownNode(piece.EndEndpoint);
                    if (start == Entity.Null || end == Entity.Null || start == end
                        || !_prefabs.TryGetValue(piece.PrefabId, out Entity prefab) || prefab == Entity.Null) return;
                    var key = EdgeKey(start, end, prefab);
                    string id = piece.Planned.PieceId;
                    _appliedPasses.TryGetValue(piece, out string? pass);
                    if (!planned.TryGetValue(key, out var previous)) planned.Add(key, (id, pass ?? string.Empty));
                    else if (previous?.Piece != id || previous?.Pass != (pass ?? string.Empty)) planned[key] = null;
                }

                (float3? Position, int? Degree) ReadNode(Entity node)
                {
                    if (nodes.TryGetValue(node, out var data)) return data;
                    data = (EntityManager.HasComponent<Node>(node) ? EntityManager.GetComponentData<Node>(node).m_Position : (float3?)null,
                        EntityManager.HasBuffer<ConnectedEdge>(node) ? EntityManager.GetBuffer<ConnectedEdge>(node, true).Length : (int?)null);
                    nodes.Add(node, data);
                    return data;
                }
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not read built edges for " + _what + ": " + ex.Message); }
        }

        private static (Entity, Entity, Entity) EdgeKey(Entity start, Entity end, Entity prefab) =>
            start.Index < end.Index ? (start, end, prefab) : (end, start, prefab);

        private static void WriteBuiltEdges(string folder, string file, string layer, List<BuiltEdgeRow> rows, bool capped, string? unjoinedNote)
        {
            try
            {
                Directory.CreateDirectory(folder);
                using (var writer = new StreamWriter(Path.Combine(folder, file), false, new UTF8Encoding(false)) { NewLine = "\n" })
                {
                    writer.WriteLine(BuiltEdgesHeader);
                    foreach (BuiltEdgeRow row in rows) writer.WriteLine(row.ToTsv());
                }
                Import.ImportLog.Write(layer + ": " + rows.Count + " built edges written to " + file + (capped ? " (row cap reached)" : string.Empty)
                    + (unjoinedNote == null ? string.Empty : "; " + unjoinedNote));
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not write " + file + ": " + ex.Message); }
        }

        public string? UnjoinedRoadEnds { get; private set; }

        private sealed class BuiltEdgeRow
        {
            public BuiltEdgeRow(Entity entity, Edge edge, string prefab, string prefabId, string? planned, string? pass, Curve curve,
                (float3? Position, int? Degree) start, (float3? Position, int? Degree) end, float2? elevation, EdgeGeometry? geometry)
            {
                _entity = entity; _edge = edge; _prefab = prefab; _prefabId = prefabId; _planned = planned; _pass = pass;
                _curve = curve; _start = start; _end = end; _elevation = elevation; _geometry = geometry;
            }

            public readonly Entity _entity;
            public readonly Edge _edge;
            public string? PlannedPiece => _planned;
            private readonly string _prefab, _prefabId;
            private readonly string? _planned, _pass;
            public readonly Curve _curve;
            public readonly (float3? Position, int? Degree) _start, _end;
            public Entity StartUnjoined, EndUnjoined;
            private readonly float2? _elevation;
            private readonly EdgeGeometry? _geometry;

            public string ToTsv()
            {
                Bezier4x3 curve = _curve.m_Bezier;
                return string.Join("\t", I(_entity.Index), I(_entity.Version), _prefab, _prefabId, Clean(_planned),
                    Point3(curve.a), Point3(curve.b), Point3(curve.c), Point3(curve.d), Number(_curve.m_Length),
                    NodeId(_edge.m_Start), Point3(_start.Position), I(_start.Degree),
                    NodeId(_edge.m_End), Point3(_end.Position), I(_end.Degree), Pair(_elevation),
                    Outline(_geometry?.m_Start), Outline(_geometry?.m_End), Clean(_pass), NodeId(StartUnjoined), NodeId(EndUnjoined));
            }

            private static string Outline(Segment? s) => s.HasValue
                ? Bezier(s.Value.m_Left) + "\t" + Bezier(s.Value.m_Right) + "\t" + Pair(s.Value.m_Length) : "\t\t";
            private static string Bezier(Bezier4x3 b) => string.Join(";", Point3(b.a), Point3(b.b), Point3(b.c), Point3(b.d));
            private static string NodeId(Entity e) => e == Entity.Null ? string.Empty : I(e.Index) + ":" + I(e.Version);
            private static string I(int? i) => i?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            private static string Number(float f) => f.ToString("R", CultureInfo.InvariantCulture);
            private static string Pair(float2? p) => p.HasValue ? Number(p.Value.x) + "," + Number(p.Value.y) : string.Empty;
            private static string Point3(float3? p) => p.HasValue ? Number(p.Value.x) + "," + Number(p.Value.y) + "," + Number(p.Value.z) : string.Empty;
        }
    }
}
