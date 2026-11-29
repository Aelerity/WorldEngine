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
        private const string CensusHeader = "piece_id\tsource_way\tosm_class\tphase\tfirst_pass_reason\tfirst_pass_cause\tfirst_pass_blame"
            + "\tcandidate_kind\tchange\tprefab_before\tprefab_after\thandle_move_m\tchange_m\tpart_count\tverdict\terror_positions"
            + "\tpreview_id\tfirst_pass_preview_id\tbatch_size";
        private const string CensusGeometryHeader = "preview_id\trecord\tentity\towner_or_original\tsource_way\tpiece_id\tpart_or_blame"
            + "\tprefab\tedge_composition\tstart_composition\tend_composition\tstart_node\tend_node\tcurve_a\tcurve_b\tcurve_c\tcurve_d"
            + "\tposition\terror_type\tangle_deg\tnew_length_m\tneighbour_length_m\tneighbour_width_m\tarm_count\tdefinition_index\ttemp_flags";

        private sealed class Census
        {
            public readonly string Stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            public readonly SubmissionSeeds Seeds = new SubmissionSeeds();
            public readonly Dictionary<Entity, RoadSubmission> Built = new Dictionary<Entity, RoadSubmission>();
            public readonly List<RoadSubmission> Placed = new List<RoadSubmission>();
            public readonly Dictionary<RoadSubmission, (string Preview, string Cause, string Blame, RoadPoint? Mark)> First =
                new Dictionary<RoadSubmission, (string, string, string, RoadPoint?)>();
            public readonly Dictionary<RoadSubmission, RoadCensusCandidate> ByPart = new Dictionary<RoadSubmission, RoadCensusCandidate>();
            public readonly Dictionary<RoadCensusCandidate, (Entity Edge, RoadSubmission Road)> Neighbours =
                new Dictionary<RoadCensusCandidate, (Entity, RoadSubmission)>();
            public readonly Dictionary<RoadSubmission, List<Entity>> PartEdges = new Dictionary<RoadSubmission, List<Entity>>();
            public readonly Dictionary<Entity, List<(string Type, float3 Position)>> Icons = new Dictionary<Entity, List<(string, float3)>>();
            public readonly List<CensusError> Errors = new List<CensusError>();
            public readonly List<string> Rows = new List<string>();
            public readonly List<string> Geometry = new List<string>();
            public readonly HashSet<string> Saved = new HashSet<string>();
            public readonly IReadOnlyDictionary<string, string> Highways;
            public readonly bool Record;
            public bool Active;
            public int Preview;
            public int PreviewsAtStart;
            public float Started;
            public Census(RoadsPlan plan, bool record)
            {
                Record = record;
                Highways = record ? plan.SourceHighways() : new Dictionary<string, string>();
            }
        }

        private sealed class CensusError
        {
            public Entity Entity;
            public Entity Root;
            public string Reason = string.Empty;
            public BlameHow How;
            public List<RoadSubmission> Pieces = null!;
        }

        private Census? _census;
        private bool CensusPreview => _census?.Active == true;
        private bool CensusCollecting => CensusPreview || _census?.Record == true && !_census.Saved.Contains(CensusPhase) && !_retrying && _alternatives == null;
        private SubmissionSeeds CurrentSeeds => CensusPreview ? _census!.Seeds : _seeds;
        private string CensusPhase => _phase ?? "ground";

        private bool AdvanceCensus()
        {
            Census? c = _census;
            if (c?.Record != true || c.Saved.Contains(CensusPhase)) return false;
            if (!c.Active && _setAside.Count > 0)
            {
                if (_guard.LastTimedOut && _tempEdges.CalculateEntityCount() > 0)
                {
                    Mod.Log.Warn("WorldEngine could not start the " + CensusPhase + " census because the first-pass preview did not clear");
                    SaveCensusPhase(CensusPhase);
                    return false;
                }
                try
                {
                    c.Started = UnityEngine.Time.realtimeSinceStartup;
                    c.PreviewsAtStart = _previews;
                    var requests = OrderedSetAside().Select(s =>
                    {
                        c.First.TryGetValue(s, out var first);
                        return new RoadCensusRequest(s, FlaggedClearance(s), first.Mark);
                    }).ToArray();
                    var candidates = _roadPlan!.CensusCandidates(requests, c.Placed);
                    PrepareCensusBatches(c, candidates);
                    c.Active = true;
                    Import.ImportLog.Write("roads " + CensusPhase + " census: " + candidates.Count + " candidate previews in " + _breaks.Count + " batches");
                    return true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Warn("WorldEngine could not plan the " + CensusPhase + " census: " + ex.Message);
                }
            }

            SaveCensusPhase(CensusPhase);
            return false;
        }

        private void PrepareCensusBatches(Census c, IReadOnlyList<RoadCensusCandidate> candidates)
        {
            var queue = new List<RoadSubmission>();
            var breaks = new List<int>();
            // A solo replay distinguishes a batch refusal from one at the first pass's settled network.
            foreach (RoadCensusCandidate candidate in candidates.Where(a => a.Kind == "original"))
                AddBatch(new[] { candidate });

            var groups = candidates.Where(a => a.Kind != "original").GroupBy(a => a.Original).Select(g => g.ToArray()).ToArray();
            int rounds = groups.Select(g => g.Length).DefaultIfEmpty().Max();
            for (int i = 0; i < rounds; i++)
            {
                var round = groups.Where(g => g.Length > i).Select(g => g[i]).ToDictionary(a => a.Original);
                var gradedGroups = round.Values.GroupBy(a => _raisedPhase ? _bridgeOf[a.Original] : 0);
                foreach (var group in gradedGroups)
                {
                    // Reserve two definitions per candidate when the round contains a split.
                    int size = _batchSize / group.Max(a => a.Parts.Count);
                    foreach (var batch in SubmissionBatches.Plan(group.Select(a => a.Original), size, Keys))
                        AddBatch(batch.Select(s => round[s]));
                }
            }
            _breaks.Clear();
            _breaks.UnionWith(breaks);
            _independentBatches = false;
            _queue = queue;
            _cursor = 0;

            IEnumerable<string> Keys(RoadSubmission piece)
            {
                foreach (string endpoint in SubmissionBatches.Endpoints(piece))
                {
                    yield return endpoint;
                    Entity node = KnownNode(endpoint);
                    if (node == Entity.Null || !EntityManager.HasBuffer<ConnectedEdge>(node)) continue;
                    var arms = EntityManager.GetBuffer<ConnectedEdge>(node, true);
                    foreach (ConnectedEdge arm in arms) yield return "edge:" + EntityCode(arm.m_Edge);
                }
            }

            void AddBatch(IEnumerable<RoadCensusCandidate> batch)
            {
                breaks.Add(queue.Count);
                foreach (RoadCensusCandidate candidate in batch)
                    foreach (RoadSubmission part in candidate.Parts)
                    {
                        c.ByPart.Add(part, candidate);
                        if (_raisedPhase) _bridgeOf[part] = _bridgeOf[candidate.Original];
                        queue.Add(part);
                    }
            }
        }

        private void IndexCensusBuilt()
        {
            Census? c = _census;
            if (c == null || !c.Record && (_raisedPhase || _retrying)) return;
            c.Placed.AddRange(_batch);
            try { IndexBuilt(); }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not identify recently built census edges: " + ex.Message); }

            void IndexBuilt()
            {
                // ResolveNodes has found the settled endpoints. Follow edges from them while their
                // seed and centreline still match the applied course (including game-split parts).
                var visited = new HashSet<Entity>();
                var nodes = _batch.SelectMany(SubmissionBatches.Endpoints).Select(KnownNode)
                    .Where(n => n != Entity.Null).Distinct().ToList();
                var seenNodes = new HashSet<Entity>(nodes);
                for (int n = 0; n < nodes.Count; n++)
                {
                    Entity node = nodes[n];
                    if (!EntityManager.HasBuffer<ConnectedEdge>(node)) continue;
                    var arms = EntityManager.GetBuffer<ConnectedEdge>(node, true);
                    foreach (ConnectedEdge arm in arms)
                    {
                        Entity edge = arm.m_Edge;
                        if (!visited.Add(edge) || !EntityManager.HasComponent<Edge>(edge)
                            || EntityManager.HasComponent<Deleted>(edge) || EntityManager.HasComponent<Temp>(edge)
                            || !EntityManager.HasComponent<PseudoRandomSeed>(edge) || !EntityManager.HasComponent<Curve>(edge)
                            || !CurrentSeeds.TryPiece(EntityManager.GetComponentData<PseudoRandomSeed>(edge).m_Seed, out int i, out _)
                            || i >= _batch.Count || c.Built.ContainsKey(edge)) continue;
                        RoadSubmission piece = _batch[i];
                        float3 midpoint = MathUtils.Position(EntityManager.GetComponentData<Curve>(edge).m_Bezier, 0.5f);
                        if (PrefabEntity(edge) != Prefab(piece.PrefabId) || !ErrorBlame.OnPiece(piece, midpoint.x, midpoint.z)) continue;
                        c.Built.Add(edge, piece);
                        Edge link = EntityManager.GetComponentData<Edge>(edge);
                        if (seenNodes.Add(link.m_Start)) nodes.Add(link.m_Start);
                        if (seenNodes.Add(link.m_End)) nodes.Add(link.m_End);
                    }
                }
            }
        }

        private void CaptureFirstPass(IReadOnlyList<RoadRefusal> errors)
        {
            Census? c = _census;
            if (c?.Record != true) return;
            try { Capture(); }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not capture the first-pass census preview: " + ex.Message); }

            void Capture()
            {
                string id = CaptureCensusGeometry("first-pass");
                var junctions = new List<(RoadSubmission Piece, Entity Neighbour)>();
                foreach (RoadRefusal error in errors)
                {
                    var marks = c.Errors.Where(e => e.Pieces.Contains(error.Submission)
                        || e.How == BlameHow.Unmapped && errors.Count == 1 && _seeded.Count == 1).ToArray();
                    c.First[error.Submission] = (id, CensusTypes(marks), string.Join(", ", marks.Select(m => BlameTally.Code(m.How)).Distinct()),
                        marks.SelectMany(CensusIcons).Where(i => i.Type == nameof(ErrorType.NotEnoughClearance))
                            .Select(i => (RoadPoint?)Point(i.Position)).FirstOrDefault());
                    foreach (Entity neighbour in marks.Where(m => m.How == BlameHow.DisturbedEdge
                        && CensusIcons(m).Any(i => i.Type == nameof(ErrorType.InvalidShape))).Select(m => m.Root).Distinct())
                        junctions.Add((error.Submission, neighbour));
                }
                // Keep every piece's preview link even if reading optional junction details fails.
                foreach (var junction in junctions) CaptureJunction(id, junction.Piece, junction.Neighbour);
            }
        }

        private void CensusMissingPrefabs()
        {
            if (!CensusPreview) return;
            Census c = _census!;
            var missing = _batch.Where(s => Prefab(s.PrefabId) == Entity.Null).Select(s => c.ByPart[s]).Distinct().ToArray();
            foreach (RoadCensusCandidate candidate in missing)
            {
                if (GroundRecoveryActive) _cannotOmitService.Add(candidate.Original);
                else RecordCensus(candidate, "missing prefab", "", "", 0);
                foreach (RoadSubmission part in candidate.Parts) _batch.Remove(part);
            }
        }

        private void ReadCensusPreview(bool unexplained, HashSet<int> generated)
        {
            Census c = _census!;
            var candidates = _batch.Select(s => c.ByPart[s]).Distinct().ToArray();
            var verdicts = new Dictionary<RoadCensusCandidate, (string Verdict, string Positions)>();
            foreach (RoadCensusCandidate candidate in candidates)
            {
                var errors = CandidateErrors(candidate);
                string verdict = CensusTypes(errors);
                if (!CensusNeighbourChanged(candidate)) verdict = "no replacement preview";
                else if (verdict.Length == 0)
                    verdict = candidate.Parts.Any(p => !generated.Contains(_seeded.IndexOf(p))) ? "no generated road"
                        : !CensusPartsJoin(candidate) ? "split parts did not join"
                        : "accepted";
                string positions = string.Join(" | ", errors.SelectMany(CensusIcons).Select(i => CensusVector(i.Position)).Distinct());
                verdicts.Add(candidate, (verdict, positions));
                if (!_raisedPhase && candidate.Kind == "original" && verdict.Contains(nameof(ErrorType.InvalidShape)))
                    QueueCensusJunction(candidate.Original, errors);
            }
            if (GroundRecoveryActive)
            {
                var verdict = verdicts.Single();
                ReadGroundRecovery(verdict.Key, verdict.Value.Verdict);
                return;
            }
            string id = verdicts.Values.All(v => v.Verdict == "accepted") ? NextCensusPreview() : CaptureCensusGeometry("census");
            if (unexplained && candidates.Length > 1)
            {
                // Keep the failed batch's geometry, then get a verdict on each candidate on its own.
                _halves.InsertRange(0, candidates.Select(a => a.Parts.ToList()));
            }
            else
                foreach (RoadCensusCandidate candidate in candidates)
                    RecordCensus(candidate, verdicts[candidate].Verdict, verdicts[candidate].Positions, id, candidates.Length);
            _batch.Clear();
            Discard();

            CensusError[] CandidateErrors(RoadCensusCandidate a) => c.Errors.Where(e => e.How == BlameHow.Unmapped
                || a.Parts.Any(e.Pieces.Contains)
                || c.Neighbours.TryGetValue(a, out var n) && EntityManager.HasComponent<Temp>(e.Root)
                    && EntityManager.GetComponentData<Temp>(e.Root).m_Original == n.Edge).ToArray();
        }

        private bool CensusPartsJoin(RoadCensusCandidate candidate)
        {
            for (int i = 1; i < candidate.Parts.Count; i++)
            {
                var left = new HashSet<Entity>(Endpoints(candidate.Parts[i - 1]));
                if (!Endpoints(candidate.Parts[i]).Any(left.Contains)) return false;
            }
            return true;

            IEnumerable<Entity> Endpoints(RoadSubmission part)
            {
                if (!_census!.PartEdges.TryGetValue(part, out var entities)) yield break;
                foreach (Entity entity in entities)
                {
                    Edge edge = EntityManager.GetComponentData<Edge>(entity);
                    if (edge.m_Start != Entity.Null) yield return edge.m_Start;
                    if (edge.m_End != Entity.Null) yield return edge.m_End;
                }
            }
        }

        private void RecordCensus(RoadCensusCandidate candidate, string verdict, string positions, string id, int batchSize)
        {
            Census c = _census!;
            RoadSubmission s = candidate.Original;
            c.First.TryGetValue(s, out var first);
            c.Highways.TryGetValue(s.SourceId, out string? highway);
            c.Rows.Add(CensusRow(s.PieceId, s.SourceId, highway, CensusPhase,
                _setAsideReasons[s], first.Cause, first.Blame, candidate.Kind, candidate.Change,
                s.PrefabId, string.Join(", ", candidate.Parts.Select(p => p.PrefabId).Distinct()),
                CensusNumber(candidate.HandleMoveMetres), CensusNumber(candidate.ChangeMetres), CensusNumber(candidate.Parts.Count),
                verdict, positions, id, first.Preview, CensusNumber(batchSize)));
        }

        private string NextCensusPreview() => (++_census!.Preview).ToString(CultureInfo.InvariantCulture);

        private string CaptureCensusGeometry(string pass)
        {
            Census c = _census!;
            string id = NextCensusPreview();
            var parts = c.PartEdges.SelectMany(p => p.Value.Select(e => (Entity: e, Piece: p.Key)))
                .ToDictionary(p => p.Entity, p => p.Piece);
            var nodes = new HashSet<Entity>();
            using (NativeArray<Entity> temporaryNodes = _tempNodes.ToEntityArray(Allocator.Temp))
                foreach (Entity node in temporaryNodes) nodes.Add(node);
            for (int i = 0; i < _seeded.Count; i++)
            {
                RoadSubmission piece = _seeded[i];
                c.Geometry.Add(CensusGeometryRow(id, pass, source: piece.SourceId, piece: piece.Planned.PieceId,
                    part: CensusPreview ? c.ByPart[piece].Kind + ": " + c.ByPart[piece].Change : null,
                    prefab: piece.PrefabId, definition: CensusNumber(i)));
            }
            using (NativeArray<Entity> edges = _tempEdges.ToEntityArray(Allocator.Temp))
                foreach (Entity e in edges)
                {
                    Edge edge = EntityManager.GetComponentData<Edge>(e);
                    Temp temp = EntityManager.GetComponentData<Temp>(e);
                    Composition comp = EntityManager.HasComponent<Composition>(e) ? EntityManager.GetComponentData<Composition>(e) : default;
                    Bezier4x3? curve = EntityManager.HasComponent<Curve>(e) ? EntityManager.GetComponentData<Curve>(e).m_Bezier : (Bezier4x3?)null;
                    parts.TryGetValue(e, out RoadSubmission? input);
                    c.Built.TryGetValue(temp.m_Original, out RoadSubmission? built);
                    var piece = input ?? built;
                    c.Geometry.Add(CensusGeometryRow(id, "edge", e, temp.m_Original, piece?.SourceId, piece?.Planned.PieceId,
                        null, CensusPrefab(e),
                        CompositionCode(comp.m_Edge), CompositionCode(comp.m_StartNode), CompositionCode(comp.m_EndNode),
                        EntityCode(edge.m_Start), EntityCode(edge.m_End),
                        curve.HasValue ? CensusVector(curve.Value.a) : null, curve.HasValue ? CensusVector(curve.Value.b) : null,
                        curve.HasValue ? CensusVector(curve.Value.c) : null, curve.HasValue ? CensusVector(curve.Value.d) : null,
                        definition: input == null ? null : CensusNumber(_seeded.IndexOf(input)), flags: temp.m_Flags.ToString()));
                    if (CensusPreview && _seeded.Count == 1 && edge.m_Start != Entity.Null && edge.m_End != Entity.Null
                        && c.ByPart[_seeded[0]].Kind == "original" && (temp.m_Flags & TempFlags.Delete) == 0)
                        CaptureCensusOutlines(id, e, edge);
                    nodes.Add(edge.m_Start);
                    nodes.Add(edge.m_End);
                }
            foreach (CensusError error in c.Errors)
            {
                if (EntityManager.HasComponent<Node>(error.Root)) nodes.Add(error.Root);
                var icons = CensusIcons(error);
                if (icons.Count == 0) WriteError(error.Reason, null);
                foreach (var icon in icons) WriteError(icon.Type, CensusVector(icon.Position));

                void WriteError(string type, string? position) =>
                    c.Geometry.Add(CensusGeometryRow(id, "error", error.Entity, error.Root,
                        piece: string.Join(", ", error.Pieces.Select(s => s.Planned.PieceId).Distinct()),
                        part: BlameTally.Code(error.How), position: position, error: type));
            }
            foreach (Entity node in nodes)
                if (node != Entity.Null && EntityManager.HasComponent<Node>(node))
                {
                    Entity original = EntityManager.HasComponent<Temp>(node) ? EntityManager.GetComponentData<Temp>(node).m_Original : Entity.Null;
                    c.Geometry.Add(CensusGeometryRow(id, "node", node, original, prefab: CensusPrefab(node),
                        position: CensusVector(EntityManager.GetComponentData<Node>(node).m_Position)));
                }
            return id;
        }

        private void CaptureCensusOutlines(string id, Entity entity, Edge edge)
        {
            // These are the actual temporary segments ValidationHelpers.CheckGeometryShape reads.
            if (EntityManager.HasComponent<EdgeGeometry>(entity))
            {
                EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(entity);
                Write("edge-start-outline", edge.m_Start, geometry.m_Start);
                Write("edge-end-outline", edge.m_End, geometry.m_End);
            }
            if (EntityManager.HasComponent<StartNodeGeometry>(entity))
            {
                EdgeNodeGeometry geometry = EntityManager.GetComponentData<StartNodeGeometry>(entity).m_Geometry;
                Write("start-node-left-outline", edge.m_Start, geometry.m_Left);
                Write("start-node-right-outline", edge.m_Start, geometry.m_Right);
            }
            if (EntityManager.HasComponent<EndNodeGeometry>(entity))
            {
                EdgeNodeGeometry geometry = EntityManager.GetComponentData<EndNodeGeometry>(entity).m_Geometry;
                Write("end-node-left-outline", edge.m_End, geometry.m_Left);
                Write("end-node-right-outline", edge.m_End, geometry.m_Right);
            }

            void Write(string kind, Entity node, Segment segment)
            {
                Row("left", segment.m_Left, segment.m_Length.x);
                Row("right", segment.m_Right, segment.m_Length.y);
                void Row(string side, Bezier4x3 curve, float length) =>
                    _census!.Geometry.Add(CensusGeometryRow(id, kind, entity, node, part: side,
                        a: CensusVector(curve.a), b: CensusVector(curve.b), c: CensusVector(curve.c), d: CensusVector(curve.d),
                        newLength: CensusNumber(length)));
            }
        }

        private void CaptureJunction(string id, RoadSubmission piece, Entity neighbour)
        {
            Census c = _census!;
            if (!EntityManager.HasComponent<Temp>(neighbour) || !EntityManager.HasComponent<Edge>(neighbour)
                || !EntityManager.HasComponent<Curve>(neighbour) || !c.PartEdges.TryGetValue(piece, out var parts)) return;
            Entity original = EntityManager.GetComponentData<Temp>(neighbour).m_Original;
            if (original == Entity.Null) return;
            c.Built.TryGetValue(original, out RoadSubmission? source);
            Edge other = EntityManager.GetComponentData<Edge>(neighbour);
            Curve otherCurve = EntityManager.GetComponentData<Curve>(neighbour);
            Entity prefab = PrefabEntity(neighbour);
            string width = EntityManager.HasComponent<NetGeometryData>(prefab)
                ? CensusNumber(EntityManager.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth) : string.Empty;
            if (EntityManager.HasComponent<Composition>(neighbour))
            {
                Entity composition = EntityManager.GetComponentData<Composition>(neighbour).m_Edge;
                if (EntityManager.HasComponent<NetCompositionData>(composition))
                    width = CensusNumber(EntityManager.GetComponentData<NetCompositionData>(composition).m_Width);
            }
            foreach (Entity arm in parts)
            {
                if (!EntityManager.HasComponent<Curve>(arm)) continue;
                Edge edge = EntityManager.GetComponentData<Edge>(arm);
                Curve curve = EntityManager.GetComponentData<Curve>(arm);
                foreach (Entity node in new[] { edge.m_Start, edge.m_End }.Distinct())
                {
                    if (node == Entity.Null || node != other.m_Start && node != other.m_End) continue;
                    float2 a = CensusTangent(curve.m_Bezier, node == edge.m_Start), b = CensusTangent(otherCurve.m_Bezier, node == other.m_Start);
                    string angle = math.lengthsq(a) == 0 || math.lengthsq(b) == 0 ? string.Empty
                        : CensusNumber(math.degrees(math.acos(math.clamp(math.dot(a, b), -1f, 1f))));
                    string count = EntityManager.HasBuffer<ConnectedEdge>(node)
                        ? CensusNumber(EntityManager.GetBuffer<ConnectedEdge>(node, true)
                            .Count(e => !EntityManager.HasComponent<Deleted>(e.m_Edge) && (!EntityManager.HasComponent<Temp>(e.m_Edge)
                                || (EntityManager.GetComponentData<Temp>(e.m_Edge).m_Flags & TempFlags.Delete) == 0))) : string.Empty;
                    c.Geometry.Add(CensusGeometryRow(id, "junction", neighbour, original, source?.SourceId, piece.PieceId,
                        "direct:disturbed-edge", CensusPrefab(neighbour), start: EntityCode(node), end: EntityCode(arm),
                        angle: angle, newLength: CensusNumber(curve.m_Length), neighbourLength: CensusNumber(otherCurve.m_Length),
                        width: width, count: count));
                }
            }
        }

        private static float2 CensusTangent(Bezier4x3 curve, bool start)
        {
            float2 origin = (start ? curve.a : curve.d).xz;
            foreach (float3 p in start ? new[] { curve.b, curve.c, curve.d } : new[] { curve.c, curve.b, curve.a })
                if (math.lengthsq(p.xz - origin) > 1e-6f) return math.normalize(p.xz - origin);
            return float2.zero;
        }

        private IReadOnlyList<(string Type, float3 Position)> CensusIcons(CensusError error) =>
            _census!.Icons.TryGetValue(error.Entity, out var icons) ? icons : (IReadOnlyList<(string, float3)>)Array.Empty<(string, float3)>();

        private string CensusTypes(IEnumerable<CensusError> errors) => string.Join(", ", errors.SelectMany(e =>
            CensusIcons(e).Count > 0 ? CensusIcons(e).Select(i => i.Type) : new[] { e.Reason }).Distinct().OrderBy(t => t, StringComparer.Ordinal));

        private Entity PrefabEntity(Entity entity) => EntityManager.HasComponent<PrefabRef>(entity)
            ? EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab : Entity.Null;

        private string CensusPrefab(Entity entity)
        {
            Entity prefab = PrefabEntity(entity);
            return prefab != Entity.Null && World.GetExistingSystemManaged<PrefabSystem>().TryGetPrefab(prefab, out PrefabBase p)
                ? p.GetPrefabID().ToString() : EntityCode(prefab);
        }

        private string CompositionCode(Entity entity) => entity == Entity.Null ? string.Empty
            : EntityCode(entity) + (EntityManager.HasComponent<NetCompositionData>(entity)
                ? " width=" + CensusNumber(EntityManager.GetComponentData<NetCompositionData>(entity).m_Width) : "");

        private static string EntityCode(Entity entity) => entity == Entity.Null ? "" : FormattableString.Invariant($"{entity.Index}:{entity.Version}");
        private static string CensusNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static string CensusVector(float3 v) => FormattableString.Invariant($"{v.x:R},{v.y:R},{v.z:R}");
        private static string CensusRow(params string?[] columns) => string.Join("\t", columns.Select(Clean));

        private static string CensusGeometryRow(string id, string record, Entity entity = default, Entity original = default,
            string? source = null, string? piece = null, string? part = null, string? prefab = null, string? edgeComp = null,
            string? startComp = null, string? endComp = null, string? start = null, string? end = null, string? a = null,
            string? b = null, string? c = null, string? d = null, string? position = null, string? error = null,
            string? angle = null, string? newLength = null, string? neighbourLength = null, string? width = null, string? count = null,
            string? definition = null, string? flags = null) =>
            CensusRow(id, record, EntityCode(entity), EntityCode(original), source, piece, part, prefab, edgeComp, startComp, endComp,
                start, end, a, b, c, d, position, error, angle, newLength, neighbourLength, width, count, definition, flags);

        private bool StopCensus(Exception failure)
        {
            Mod.Log.Warn("WorldEngine stopped the " + (GroundRecoveryActive ? "ground recovery" : CensusPhase + " census") + ": " + failure.Message);
            _batch.Clear();
            _halves.Clear();
            _deferred.Clear();
            _cursor = _queue.Count;
            if (GroundRecoveryActive) _confirmedService.Clear();
            try
            {
                if (_guard.Pending) _stage = Stage.Emit;
                else Discard();
                return true;
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not clear the failed census preview: " + ex.Message);
                return false;
            }
        }

        private void SaveCensusPhase(string phase)
        {
            Census? c = _census;
            if (c?.Record != true || !c.Saved.Add(phase)) return;
            if (c.Active)
                Import.ImportLog.Write(FormattableString.Invariant($"roads {phase} census: {c.Rows.Count} verdicts in {_previews - c.PreviewsAtStart} previews, {UnityEngine.Time.realtimeSinceStartup - c.Started:0.00} s"));
            c.Active = false;
            string folder = Path.Combine(UnityEngine.Application.persistentDataPath, "WorldEngine", "reports");
            string path = Path.Combine(folder, "census-" + c.Stamp + "-" + phase);
            string[] rows = c.Rows.ToArray(), geometry = c.Geometry.ToArray();
            c.Rows.Clear();
            c.Geometry.Clear();
            c.First.Clear();
            c.ByPart.Clear();
            c.Neighbours.Clear();
            c.PartEdges.Clear();
            c.Icons.Clear();
            c.Errors.Clear();
            _ = Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    Write(path + ".tsv", CensusHeader, rows);
                    Write(path + "-geometry.tsv", CensusGeometryHeader, geometry);
                }
                catch (Exception ex) { Mod.Log.Warn("WorldEngine could not write the " + phase + " census: " + ex.Message); }
            });

            void Write(string file, string header, string[] lines)
            {
                using (var writer = new StreamWriter(file, false, new UTF8Encoding(false)) { NewLine = "\n" })
                {
                    writer.WriteLine(header);
                    foreach (string line in lines) writer.WriteLine(line);
                }
            }
        }
    }
}
