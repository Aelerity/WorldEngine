using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    public sealed partial class RoadSubmissionSystem
    {
        private void QueueCensusJunction(RoadSubmission piece, IReadOnlyList<CensusError> errors)
        {
            Census c = _census!;
            if (!c.PartEdges.TryGetValue(piece, out var parts)) return;
            var marks = errors.SelectMany(CensusIcons).Where(i => i.Type == nameof(ErrorType.InvalidShape)).Select(i => i.Position.xz).ToArray();
            if (marks.Length == 0) return;
            var pairs = new List<(Entity Edge, RoadSubmission Road, string Endpoint, float Similarity, RoadPoint Mark)>();
            using (NativeArray<Entity> tempEdges = _tempEdges.ToEntityArray(Allocator.Temp))
                foreach (Entity entity in tempEdges)
                {
                    Temp temp = EntityManager.GetComponentData<Temp>(entity);
                    if (temp.m_Original == Entity.Null || (temp.m_Flags & TempFlags.Delete) != 0
                        || !c.Built.TryGetValue(temp.m_Original, out RoadSubmission? neighbour)
                        || !CanPreviewNeighbour(temp.m_Original, neighbour) || !EntityManager.HasComponent<Curve>(entity)) continue;
                    Edge other = EntityManager.GetComponentData<Edge>(entity);
                    Bezier4x3 otherCurve = EntityManager.GetComponentData<Curve>(entity).m_Bezier;
                    foreach (Entity part in parts)
                    {
                        Edge arm = EntityManager.GetComponentData<Edge>(part);
                        Bezier4x3 curve = EntityManager.GetComponentData<Curve>(part).m_Bezier;
                        Add(arm.m_Start, curve, start: true, piece.StartEndpoint, piece.Start);
                        Add(arm.m_End, curve, start: false, piece.EndEndpoint, piece.End);
                    }

                    void Add(Entity node, Bezier4x3 curve, bool start, string endpoint, RoadPoint planned)
                    {
                        if (node != other.m_Start && node != other.m_End || !SubmissionBatches.Endpoints(neighbour).Contains(endpoint)) return;
                        float2 at = (start ? curve.a : curve.d).xz;
                        if (math.distance(at, Xz(planned)) > RaisedNodeMatchMetres || marks.All(m => math.distance(m, at) > 20f)) return;
                        float similarity = math.dot(CensusTangent(curve, start), CensusTangent(otherCurve, node == other.m_Start));
                        if (similarity > 0.5f)
                        {
                            float2 mark = marks.OrderBy(m => math.distancesq(m, at)).First();
                            pairs.Add((temp.m_Original, neighbour, endpoint, similarity, new RoadPoint(mark.x, mark.y)));
                        }
                    }
                }
            foreach (var pair in pairs.OrderByDescending(p => p.Similarity))
            {
                var candidates = GroundRecoveryActive
                    ? new[] { _roadPlan!.GroundJunctionRecovery(piece, pair.Road, pair.Endpoint, pair.Mark) }.OfType<RoadCensusCandidate>().ToArray()
                    : _roadPlan!.CensusJunctionCandidates(piece, pair.Road, pair.Endpoint).ToArray();
                if (candidates.Length == 0) continue;
                foreach (RoadCensusCandidate candidate in candidates)
                {
                    c.Neighbours.Add(candidate, (pair.Edge, pair.Road));
                    foreach (RoadSubmission part in candidate.Parts) c.ByPart.Add(part, candidate);
                }
                _halves.InsertRange(0, candidates.Select(a => a.Parts.ToList()));
                break;
            }
        }

        private bool CanPreviewNeighbour(Entity entity, RoadSubmission road)
        {
            if (!EntityManager.HasComponent<Edge>(entity) || !EntityManager.HasComponent<Curve>(entity)
                || EntityManager.HasComponent<Deleted>(entity) || PrefabEntity(entity) != Prefab(road.PrefabId)) return false;
            Edge edge = EntityManager.GetComponentData<Edge>(entity);
            return edge.m_Start == KnownNode(road.StartEndpoint) && edge.m_End == KnownNode(road.EndEndpoint);
        }

        private void EmitCensusNeighbour(EntityCommandBuffer buffer)
        {
            if (!CensusPreview || _batch.Count != 1) return;
            Census c = _census!;
            RoadCensusCandidate candidate = c.ByPart[_batch[0]];
            if (!c.Neighbours.TryGetValue(candidate, out var n) || !CanPreviewNeighbour(n.Edge, n.Road)) return;
            RoadSubmission replacement = candidate.NeighbourReplacement!;
            Entity prefab = Prefab(replacement.PrefabId);
            if (prefab == Entity.Null) return;
            Edge edge = EntityManager.GetComponentData<Edge>(n.Edge);
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(n.Edge).m_Bezier;
            curve.b.xz += Xz(replacement.Control1) - Xz(n.Road.Control1);
            curve.c.xz += Xz(replacement.Control2) - Xz(n.Road.Control2);
            // GenerateEdgesSystem previews this upgrade. ApplyNetSystem copies its curve back to
            // the original edge when the strict recovery preview is applied.
            Emit(buffer, prefab, curve, float2.zero, edge.m_Start, edge.m_End, 0, original: n.Edge);
        }

        private bool CensusNeighbourChanged(RoadCensusCandidate candidate)
        {
            if (!_census!.Neighbours.TryGetValue(candidate, out var n)) return true;
            RoadSubmission replacement = candidate.NeighbourReplacement!;
            if (!CanPreviewNeighbour(n.Edge, n.Road) || !_census.PartEdges.TryGetValue(candidate.Parts[0], out var incoming)) return false;
            Bezier4x3 original = EntityManager.GetComponentData<Curve>(n.Edge).m_Bezier;
            float2 expectedB = original.b.xz + Xz(replacement.Control1) - Xz(n.Road.Control1);
            float2 expectedC = original.c.xz + Xz(replacement.Control2) - Xz(n.Road.Control2);
            Entity prefab = Prefab(replacement.PrefabId);
            using (NativeArray<Entity> edges = _tempEdges.ToEntityArray(Allocator.Temp))
                foreach (Entity edge in edges)
                {
                    Temp temp = EntityManager.GetComponentData<Temp>(edge);
                    if (temp.m_Original != n.Edge || (temp.m_Flags & TempFlags.Upgrade) == 0 || PrefabEntity(edge) != prefab
                        || !EntityManager.HasComponent<Curve>(edge)) continue;
                    if (GroundRecoveryActive && (temp.m_Flags & (TempFlags.Delete | TempFlags.Replace | TempFlags.Combine)) != 0) continue;
                    Bezier4x3 actual = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
                    if (math.distance(actual.a.xz, original.a.xz) > EdgeMatchMetres || math.distance(actual.d.xz, original.d.xz) > EdgeMatchMetres) continue;
                    Edge copy = EntityManager.GetComponentData<Edge>(edge);
                    if (GroundRecoveryActive && (LiveNode(copy.m_Start) != KnownNode(n.Road.StartEndpoint)
                        || LiveNode(copy.m_End) != KnownNode(n.Road.EndEndpoint))) continue;
                    if (!incoming.Select(e => EntityManager.GetComponentData<Edge>(e)).Any(a =>
                        a.m_Start == copy.m_Start || a.m_Start == copy.m_End || a.m_End == copy.m_Start || a.m_End == copy.m_End)) continue;
                    if (replacement.PrefabId != n.Road.PrefabId
                        || math.distance(actual.b.xz, expectedB) < 0.05f && math.distance(actual.c.xz, expectedC) < 0.05f)
                        return true;
                }
            return false;

            Entity LiveNode(Entity node) => EntityManager.HasComponent<Temp>(node)
                ? EntityManager.GetComponentData<Temp>(node).m_Original : node;
        }
    }
}
