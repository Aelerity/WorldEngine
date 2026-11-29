using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Self-check after the roads, for import-progress.log (ticket #75): whether built ground-level
    /// edges sit on the game's terrain. A ground edge is one the game gave no Game.Net.Elevation
    /// (GenerateEdgesSystem adds it only for a non-zero elevation; 4 m or more from the terrain at an
    /// edge side becomes Lowered/Raised with retaining walls, CourseSplitSystem.CalculateElevation).
    /// For a sample of ground edges: the game's terrain (TerrainSystem CPU heights, which include the
    /// roads' own flattening) minus the edge's height at its middle, and the same just beyond each
    /// side of the road; plus how many edges the game built lowered or raised.
    /// </summary>
    public static class RoadGroundCheck
    {
        private const int MaxSamples = 2000;
        private const float BesideMetres = 2f;
        private const float AroundMetres = 30f;
        /// <summary>Half the playable area (14336 m): ends beyond it stand over the surroundings, not the map.</summary>
        private const float PlayableHalfMetres = 7168f;

        public static string Line(World world)
        {
            EntityManager manager = world.EntityManager;
            TerrainHeightData heights = world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
            if (!heights.isCreated) return "road ground check: the terrain heights are not available";
            int lowered = 0, raised = 0;
            using (EntityQuery elevated = manager.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Elevation>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
            using (NativeArray<Elevation> elevations = elevated.ToComponentDataArray<Elevation>(Allocator.Temp))
                for (int i = 0; i < elevations.Length; i++)
                {
                    if (math.cmin(elevations[i].m_Elevation) < 0f) lowered++;
                    else if (math.cmax(elevations[i].m_Elevation) > 0f) raised++;
                }
            var centre = new List<(float Value, float3 At)>();
            var beside = new List<(float Value, float3 At)>();
            int ground;
            using (EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Elevation>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
            using (NativeArray<Curve> curves = query.ToComponentDataArray<Curve>(Allocator.Temp))
            using (NativeArray<PrefabRef> prefabs = query.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            {
                ground = curves.Length;
                int step = Math.Max(1, curves.Length / MaxSamples);
                for (int i = 0; i < curves.Length; i += step)
                {
                    Bezier4x3 curve = curves[i].m_Bezier;
                    float3 middle = MathUtils.Position(curve, 0.5f);
                    centre.Add((TerrainUtils.SampleHeight(ref heights, middle) - middle.y, middle));
                    if (!manager.HasComponent<NetGeometryData>(prefabs[i].m_Prefab)) continue;
                    float half = manager.GetComponentData<NetGeometryData>(prefabs[i].m_Prefab).m_DefaultWidth * 0.5f + BesideMetres;
                    float3 right = new float3 { xz = math.normalizesafe(MathUtils.Right(MathUtils.Tangent(curve, 0.5f).xz)) * half };
                    beside.Add((math.max(TerrainUtils.SampleHeight(ref heights, middle + right), TerrainUtils.SampleHeight(ref heights, middle - right)) - middle.y, middle));
                }
            }
            return "road ground check: " + ground + " ground-level edges, " + lowered + " edges built lowered (cut or tunnel), " + raised + " raised; terrain minus edge height at the middle of "
                + centre.Count + " sampled ground edges: " + Spread(centre) + "; higher side " + BesideMetres.ToString("0", CultureInfo.InvariantCulture) + " m beyond the road's edge: " + Spread(beside)
                + "; " + NodeExtremes(manager, ref heights);
        }

        private enum Kind { Ground, Cut, Tunnel, Raised }

        /// <summary>
        /// Ticket #88 (Monaco's terrain spike): the ends of every built road, track and path edge against
        /// the terrain, so a node standing far off it is found from the log. Ticket #89: per kind of edge,
        /// as the game built it. Ground edges (no Elevation) should end on the terrain; cuts (lowered, not
        /// a tunnel) end at most their depth under it; a tunnel's depth under a hill is what a tunnel is,
        /// so tunnels are only counted; raised edges are left out. For ground edges also the end standing
        /// highest over the terrain around it (the mean of four points <see cref="AroundMetres"/> away),
        /// as the game raises the terrain under a ground road to the road (a spike reads 0 at the node
        /// itself). Ends outside the playable area, over the surroundings, are left out.
        /// </summary>
        private static string NodeExtremes(EntityManager manager, ref TerrainHeightData heights)
        {
            var low = new float[4]; var high = new float[4]; var counts = new int[4];
            var lowAt = new string[4]; var highAt = new string[4];
            for (int k = 0; k < 4; k++) { low[k] = float.PositiveInfinity; high[k] = float.NegativeInfinity; lowAt[k] = highAt[k] = string.Empty; }
            float spike = float.NegativeInfinity;
            string spikeAt = string.Empty;
            int outside = 0;
            using (EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
            using (NativeArray<Entity> edges = query.ToEntityArray(Allocator.Temp))
            using (NativeArray<Curve> curves = query.ToComponentDataArray<Curve>(Allocator.Temp))
            using (NativeArray<PrefabRef> prefabs = query.ToComponentDataArray<PrefabRef>(Allocator.Temp))
                for (int i = 0; i < edges.Length; i++)
                {
                    Kind kind = KindOf(manager, edges[i]);
                    string net = manager.HasComponent<RoadData>(prefabs[i].m_Prefab) ? "road" : manager.HasComponent<TrackData>(prefabs[i].m_Prefab) ? "track"
                        : manager.HasComponent<PathwayData>(prefabs[i].m_Prefab) ? "path" : "other";
                    Bezier4x3 curve = curves[i].m_Bezier;
                    foreach (float3 end in new[] { curve.a, curve.d })
                    {
                        if (math.abs(end.x) > PlayableHalfMetres || math.abs(end.z) > PlayableHalfMetres) { outside++; continue; }
                        int k = (int)kind;
                        counts[k]++;
                        if (kind == Kind.Tunnel || kind == Kind.Raised) continue;
                        float off = end.y - TerrainUtils.SampleHeight(ref heights, end);
                        if (off > high[k]) { high[k] = off; highAt[k] = net + " " + At(end); }
                        if (off < low[k]) { low[k] = off; lowAt[k] = net + " " + At(end); }
                        if (kind != Kind.Ground) continue;
                        float around = 0f;
                        for (int a = 0; a < 4; a++)
                        {
                            float angle = a * math.PI / 2f;
                            around += TerrainUtils.SampleHeight(ref heights, end + new float3(math.cos(angle) * AroundMetres, 0f, math.sin(angle) * AroundMetres));
                        }
                        float over = end.y - around / 4f;
                        if (over > spike) { spike = over; spikeAt = net + " " + At(end); }
                    }
                }
            string F(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);
            string Range(Kind k) => counts[(int)k] == 0 ? "none" : F(low[(int)k]) + " m (" + lowAt[(int)k] + ") to " + F(high[(int)k]) + " m (" + highAt[(int)k] + ")";
            return "edge ends against the terrain: " + counts[0] + " ground ends from " + Range(Kind.Ground) + ", highest over the terrain " + AroundMetres.ToString("0", CultureInfo.InvariantCulture)
                + " m around " + (spikeAt.Length == 0 ? "none" : F(spike) + " m (" + spikeAt + ")") + "; " + counts[1] + " cut ends from " + Range(Kind.Cut) + "; "
                + counts[2] + " tunnel ends and " + counts[3] + " raised ends not compared; " + outside + " ends outside the playable area left out";
        }

        /// <summary>
        /// Raised: an Elevation with no negative side. Tunnel: lowered with the Tunnel flag on the edge's
        /// composition (NetCompositionData of Composition.m_Edge). Cut: any other lowered edge.
        /// </summary>
        private static Kind KindOf(EntityManager manager, Entity edge)
        {
            if (!manager.HasComponent<Elevation>(edge)) return Kind.Ground;
            float2 elevation = manager.GetComponentData<Elevation>(edge).m_Elevation;
            if (math.cmin(elevation) >= 0f) return math.cmax(elevation) > 0f ? Kind.Raised : Kind.Ground;
            if (manager.HasComponent<Composition>(edge))
            {
                Entity composition = manager.GetComponentData<Composition>(edge).m_Edge;
                if (composition != Entity.Null && manager.HasComponent<NetCompositionData>(composition)
                    && (manager.GetComponentData<NetCompositionData>(composition).m_Flags.m_General & CompositionFlags.General.Tunnel) != 0)
                    return Kind.Tunnel;
            }
            return Kind.Cut;
        }

        private static string At(float3 p) => "(" + p.x.ToString("0", CultureInfo.InvariantCulture) + ", " + p.z.ToString("0", CultureInfo.InvariantCulture) + ")";

        private static string Spread(List<(float Value, float3 At)> values)
        {
            if (values.Count == 0) return "none";
            values.Sort((a, b) => a.Value.CompareTo(b.Value));
            string F(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);
            int far = 0;
            foreach (var v in values) if (math.abs(v.Value) > 1f) far++;
            return "min " + F(values[0].Value) + " m at " + At(values[0].At) + ", median " + F(values[values.Count / 2].Value) + " m, max " + F(values[values.Count - 1].Value) + " m at "
                + At(values[values.Count - 1].At) + " (" + far + " more than 1 m off)";
        }
    }
}
