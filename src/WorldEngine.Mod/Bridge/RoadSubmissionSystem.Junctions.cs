using System;
using System.Collections.Generic;
using System.Linq;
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
        private readonly Dictionary<string, List<(RoadSubmission Piece, bool Start)>> _appliedArms = new(StringComparer.Ordinal);
        private readonly Dictionary<RoadSubmission, string> _appliedPasses = new();
        private readonly Dictionary<string, float2> _roadSplitPositions = new(StringComparer.Ordinal);

        private void RememberRoadPass(RoadSubmission piece)
        {
            _overlapGuard?.RememberPlaced(piece);
            _appliedPasses[piece] = (_passName ?? "roads") + (_forcePreview.ContainsKey(piece) ? " forced" : "");
            Add(piece.StartEndpoint, true);
            Add(piece.EndEndpoint, false);

            void Add(string endpoint, bool start)
            {
                if (!_appliedArms.TryGetValue(endpoint, out var arms)) _appliedArms.Add(endpoint, arms = new());
                arms.Add((piece, start));
            }
        }

        private Dictionary<string, (Entity Edge, float T)> RoadJunctionSplits(ref Game.Simulation.TerrainHeightData heights)
        {
            var splits = new Dictionary<string, (Entity Edge, float T)>(StringComparer.Ordinal);
            var wanted = new Dictionary<string, float3>(StringComparer.Ordinal);
            foreach (RoadSubmission piece in _batch)
            {
                Add(piece.StartEndpoint, piece.Start, piece.StartElevationMetres, ref heights);
                Add(piece.EndEndpoint, piece.End, piece.EndElevationMetres, ref heights);
            }
            if (wanted.Count == 0) return splits;

            using NativeArray<Entity> edges = _roadEdges.ToEntityArray(Allocator.Temp);
            using NativeArray<Curve> curves = _roadEdges.ToComponentDataArray<Curve>(Allocator.Temp);
            Dictionary<long, List<int>> cells = EdgeCells(curves, EdgeSearchMetres);
            foreach (var want in wanted)
            {
                float best = float.PositiveInfinity;
                if (!cells.TryGetValue(EdgeCell(want.Value.xz), out List<int>? near)) continue;
                var arms = _appliedArms[want.Key].Select(arm =>
                {
                    RoadSubmission s = arm.Piece;
                    var course = new Bezier4x2(Xz(s.Start), Xz(s.Control1), Xz(s.Control2), Xz(s.End));
                    return (Prefab: Prefab(s.PrefabId), Probe: MathUtils.Position(course, arm.Start ? 0.25f : 0.75f));
                }).ToArray();
                foreach (int i in near)
                {
                    Bezier4x3 curve = curves[i].m_Bezier;
                    if (!NearBounds(curve.xz, want.Value.xz, EdgeSearchMetres)) continue;
                    float distance = MathUtils.Distance(curve.xz, want.Value.xz, out float t);
                    if (t <= 0f || t >= 1f || distance > EdgeSearchMetres) continue;
                    float vertical = math.abs(MathUtils.Position(curve, t).y - want.Value.y);
                    float score = distance * distance + vertical * vertical;
                    if (vertical > EdgeSearchMetres || score >= best || !EntityManager.HasComponent<Road>(edges[i])) continue;

                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(edges[i]).m_Prefab;
                    if (!RoadJunctions.SpansEndpoint(t, arms.Where(a => a.Prefab == prefab)
                        .Select(a => MathUtils.Distance(curve.xz, a.Probe, out float side) <= EdgeSearchMetres ? side : t))) continue;
                    best = score;
                    splits[want.Key] = (edges[i], t);
                }
            }
            return splits;

            void Add(string endpoint, RoadPoint p, double rise, ref Game.Simulation.TerrainHeightData terrain)
            {
                if (KnownNode(endpoint) != Entity.Null || !_appliedArms.TryGetValue(endpoint, out var arms) || arms.Count < 2) return;
                float3 position = Ground(ref terrain, p);
                position.y += (float)rise;
                if (_endpointHeights.TryGetValue(endpoint, out float shared) && math.abs(position.y - shared) <= EdgeSearchMetres)
                    position.y = shared;
                if (!wanted.ContainsKey(endpoint)) wanted.Add(endpoint, position);
            }
        }

        private bool IsLiveRoadNode(Entity node)
        {
            if (node == Entity.Null || !EntityManager.HasBuffer<ConnectedEdge>(node)) return false;
            foreach (ConnectedEdge arm in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                if (EntityManager.HasComponent<Road>(arm.m_Edge) && !EntityManager.HasComponent<Game.Common.Deleted>(arm.m_Edge)
                    && !EntityManager.HasComponent<Game.Tools.Temp>(arm.m_Edge)) return true;
            return false;
        }

        private bool HasPlacedArm(string id, Entity node, float2 position)
        {
            if (!_appliedArms.TryGetValue(id, out var arms) || !EntityManager.HasBuffer<ConnectedEdge>(node)) return false;
            foreach (ConnectedEdge arm in EntityManager.GetBuffer<ConnectedEdge>(node, true))
            {
                Entity entity = arm.m_Edge;
                if (!EntityManager.HasComponent<Road>(entity) || EntityManager.HasComponent<Game.Common.Deleted>(entity)
                    || EntityManager.HasComponent<Game.Tools.Temp>(entity)) continue;
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                Edge edge = EntityManager.GetComponentData<Edge>(entity);
                Bezier4x2 curve = EntityManager.GetComponentData<Curve>(entity).m_Bezier.xz;
                foreach (var placed in arms)
                {
                    RoadSubmission s = placed.Piece;
                    if (Prefab(s.PrefabId) != prefab) continue;
                    var course = new Bezier4x2(Xz(s.Start), Xz(s.Control1), Xz(s.Control2), Xz(s.End));
                    float2 probe = MathUtils.Position(course, placed.Start ? 0.0625f : 0.9375f);
                    if (math.distance(position, probe) <= EdgeSearchMetres) continue;
                    if (MathUtils.Distance(curve, probe, out float t) <= EdgeSearchMetres
                        && (edge.m_Start == node && t > 0f || edge.m_End == node && t < 1f)) return true;
                }
            }
            return false;
        }

        private const float EdgeCellMetres = 64f;

        private static long EdgeCell(float2 p) => EdgeCell((int)math.floor(p.x / EdgeCellMetres), (int)math.floor(p.y / EdgeCellMetres));

        private static long EdgeCell(int x, int z) => ((long)x << 32) ^ (uint)z;

        /// <summary>
        /// The edges by the 64 m cells their control points' box (grown by the radius) reaches, in
        /// the order of the array: the cell of a point holds every edge whose box contains the point,
        /// so a search of that cell finds what a search of all edges finds, in the same order.
        /// Searching all edges for every join took 204 s of the 467 s of Budapest's first path pass
        /// (99,000 road edges, 2026-11-30).
        /// </summary>
        private static Dictionary<long, List<int>> EdgeCells(NativeArray<Curve> curves, float radius)
        {
            var cells = new Dictionary<long, List<int>>();
            for (int i = 0; i < curves.Length; i++)
            {
                Bezier4x2 xz = curves[i].m_Bezier.xz;
                float2 min = math.min(math.min(xz.a, xz.b), math.min(xz.c, xz.d)) - radius, max = math.max(math.max(xz.a, xz.b), math.max(xz.c, xz.d)) + radius;
                if (!math.all(math.isfinite(min)) || !math.all(math.isfinite(max))) continue;
                int x0 = (int)math.floor(min.x / EdgeCellMetres), x1 = (int)math.floor(max.x / EdgeCellMetres);
                int z0 = (int)math.floor(min.y / EdgeCellMetres), z1 = (int)math.floor(max.y / EdgeCellMetres);
                for (int x = x0; x <= x1; x++)
                    for (int z = z0; z <= z1; z++)
                    {
                        long key = EdgeCell(x, z);
                        if (!cells.TryGetValue(key, out List<int>? list)) cells.Add(key, list = new List<int>());
                        list.Add(i);
                    }
            }
            return cells;
        }

        private static bool NearBounds(Bezier4x2 curve, float2 p, float radius)
        {
            float2 min = math.min(math.min(curve.a, curve.b), math.min(curve.c, curve.d)) - radius;
            float2 max = math.max(math.max(curve.a, curve.b), math.max(curve.c, curve.d)) + radius;
            return !math.any(p < min) && !math.any(p > max);
        }

        private static int CheckUnjoinedRoadEnds(IReadOnlyList<BuiltEdgeRow> rows)
        {
            const float horizontal = 0.5f, vertical = 4f, cell = 32f;
            var grid = new Dictionary<int2, List<BuiltEdgeRow>>();
            foreach (BuiltEdgeRow road in rows)
            {
                Bezier4x2 curve = road._curve.m_Bezier.xz;
                int2 min = Bucket(math.min(math.min(curve.a, curve.b), math.min(curve.c, curve.d)) - horizontal);
                int2 max = Bucket(math.max(math.max(curve.a, curve.b), math.max(curve.c, curve.d)) + horizontal);
                for (int x = min.x; x <= max.x; x++)
                    for (int z = min.y; z <= max.y; z++)
                    {
                        var key = new int2(x, z);
                        if (!grid.TryGetValue(key, out var nearby)) grid.Add(key, nearby = new());
                        nearby.Add(road);
                    }
            }

            int count = 0;
            foreach (BuiltEdgeRow road in rows)
            {
                road.StartUnjoined = Find(road, road._edge.m_Start, road._start);
                road.EndUnjoined = Find(road, road._edge.m_End, road._end);
                if (road.StartUnjoined != Entity.Null) count++;
                if (road.EndUnjoined != Entity.Null) count++;
            }
            return count;

            Entity Find(BuiltEdgeRow road, Entity node, (float3? Position, int? Degree) end)
            {
                if (end.Degree != 1 || !end.Position.HasValue || !grid.TryGetValue(Bucket(end.Position.Value.xz), out var nearby)) return Entity.Null;
                float3 at = end.Position.Value;
                float best = horizontal;
                Entity host = Entity.Null;
                foreach (BuiltEdgeRow other in nearby)
                {
                    if (other == road || other._edge.m_Start == node || other._edge.m_End == node) continue;
                    Bezier4x3 curve = other._curve.m_Bezier;
                    float distance = MathUtils.Distance(curve.xz, at.xz, out float t);
                    if (t <= 0f || t >= 1f || distance >= best || math.abs(MathUtils.Position(curve, t).y - at.y) >= vertical) continue;
                    best = distance;
                    host = other._entity;
                }
                return host;
            }

            static int2 Bucket(float2 point) => (int2)math.floor(point / cell);
        }
    }
}
