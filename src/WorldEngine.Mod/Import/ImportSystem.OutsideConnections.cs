using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;
using NetOutsideConnection = Game.Net.OutsideConnection;
using ObjectOutsideConnection = Game.Objects.OutsideConnection;
using ObjectSubObject = Game.Objects.SubObject;
using PrefabSubObject = Game.Prefabs.SubObject;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Outside connections Layer step of an Import: nothing to build (the Roads and Rail Layers
    /// already ended the main roads and lines on the border); once they are built, reads each
    /// border node back and logs and reports whether the game made the outside connection.
    /// </summary>
    /// <remarks>
    /// Verified in the installed Game.dll (1.6.4f1):
    /// <list type="bullet">
    /// <item>Game.Tools.GenerateNodesSystem.CreateNodesJob adds Game.Net.OutsideConnection to a new
    /// node whose position lies outside TerrainUtils.GetBounds(heightData) shrunk by 0.1 m.</item>
    /// <item>Game.Objects.SubObjectSystem places the net prefab's sub-objects flagged
    /// SubObjectFlags.RequireOutsideConnection only on such a node: the outside connection object
    /// (Game.Objects.OutsideConnection, prefab OutsideConnectionData), owned by the node.</item>
    /// <item>Game.Net.OutsideConnectionSystem links those objects' nodes into the outside network.</item>
    /// <item>Game.Net.GeometrySystem trims the road outline at the terrain bounds on such a node, and
    /// Game.Tools.NetToolSystem.HandleWorldSize snaps a hand-drawn end to the bound plus half the
    /// road's width: where the plan puts the end.</item>
    /// </list>
    /// </remarks>
    public sealed partial class ImportSystem
    {
        /// <summary>Frames after the last network Layer before the border nodes are read (sub-objects are made a frame or two after the nodes).</summary>
        private const int FramesBeforeConnectionCheck = 30;

        /// <summary>A built node this close (metres, horizontally) to a planned border end is that end.</summary>
        private const float ConnectionMatchMetres = 3f;

        private int _connectionWait;

        /// <summary>Advances the Outside connections Layer by one frame; true when it is done.</summary>
        private bool ApplyOutsideConnections(OutsideConnectionsPlan plan)
        {
            if (_roads != null && _roads.IsBusy) return false;
            if (_connectionWait++ < FramesBeforeConnectionCheck) return false;
            _connectionWait = 0;
            ShowProgress(PanelTexts.BorderNodesProgress);
            EntityManager manager = EntityManager;

            TerrainHeightData heights = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData();
            Bounds3 bounds = TerrainUtils.GetBounds(ref heights);
            float planned = (float)(PlayableWidth() / 2f - PlayableWidth() / 4096f / 2f);
            ImportLog.Write("outside connections: game terrain bounds x " + F(bounds.min.x) + ".." + F(bounds.max.x) + ", z " + F(bounds.min.z) + ".." + F(bounds.max.z)
                + " (heightmap " + heights.resolution.x + "); the plan assumed +-" + F(planned) + "; " + plan.Connections.Count + " connections planned");
            LogPrefabs(plan);

            var notMade = new Dictionary<PlannedOutsideConnection, string>();
            EntityQuery nodes = manager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<ConnectedEdge>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            try
            {
                using NativeArray<Entity> entities = nodes.ToEntityArray(Allocator.Temp);
                using NativeArray<Node> data = nodes.ToComponentDataArray<Node>(Allocator.Temp);
                // Only nodes near the border can be a border end.
                var near = new List<int>();
                float edge = math.min(math.min(-bounds.min.x, bounds.max.x), math.min(-bounds.min.z, bounds.max.z)) - 40f;
                for (int i = 0; i < data.Length; i++)
                    if (math.abs(data[i].m_Position.x) > edge || math.abs(data[i].m_Position.z) > edge) near.Add(i);
                int index = 0;
                foreach (PlannedOutsideConnection c in plan.Connections)
                {
                    index++;
                    var at = new float2((float)c.Position.X, (float)c.Position.Z);
                    int best = -1;
                    float distance = ConnectionMatchMetres;
                    foreach (int i in near)
                    {
                        float d = math.distance(data[i].m_Position.xz, at);
                        if (d < distance) { distance = d; best = i; }
                    }
                    string where = c.Kind.ToString().ToLowerInvariant() + " " + c.Feature + " " + c.Border.ToString().ToLowerInvariant() + " " + c.Direction.ToString().ToLowerInvariant()
                        + " " + c.PrefabId + " at " + c.Position;
                    if (best < 0)
                    {
                        notMade[c] = "the game built no road node at the border end (the road or track there was refused)";
                        ImportLog.Write("outside connection " + index + "/" + plan.Connections.Count + " " + where + ": NO NODE within " + F(ConnectionMatchMetres) + " m");
                        continue;
                    }
                    Entity node = entities[best];
                    float3 p = data[best].m_Position;
                    float beyond = math.max(math.max(p.x - bounds.max.x, bounds.min.x - p.x), math.max(p.z - bounds.max.z, bounds.min.z - p.z));
                    bool flagged = manager.HasComponent<NetOutsideConnection>(node);
                    int markers = 0;
                    if (manager.HasBuffer<ObjectSubObject>(node))
                    {
                        DynamicBuffer<ObjectSubObject> subs = manager.GetBuffer<ObjectSubObject>(node, true);
                        for (int k = 0; k < subs.Length; k++)
                            if (manager.Exists(subs[k].m_SubObject) && manager.HasComponent<ObjectOutsideConnection>(subs[k].m_SubObject)) markers++;
                    }
                    int edges = manager.GetBuffer<ConnectedEdge>(node, true).Length;
                    ImportLog.Write("outside connection " + index + "/" + plan.Connections.Count + " " + where + ": node " + F(distance) + " m off, " + F(beyond) + " m beyond the bound, "
                        + edges + " edges, Game.Net.OutsideConnection " + (flagged ? "yes" : "NO") + ", outside connection objects " + markers + (flagged && markers > 0 ? ": MADE" : ": NOT MADE"));
                    if (!flagged) notMade[c] = "the game did not mark the border node as an outside connection";
                    else if (markers == 0) notMade[c] = "the game marked the border node but placed no outside connection object on it (the road type may have none)";
                }
            }
            finally { nodes.Dispose(); }

            ImportLog.Write("outside connections: " + (plan.Connections.Count - notMade.Count) + " of " + plan.Connections.Count + " made");
            _report = _report!.WithOutsideConnectionsChecked(plan, notMade);
            return true;
        }

        // Which used prefabs carry the game's outside connection object (a RequireOutsideConnection sub-object).
        private void LogPrefabs(OutsideConnectionsPlan plan)
        {
            var inspector = new RoadPrefabCapabilityInspector(World);
            EntityManager manager = EntityManager;
            foreach (string id in plan.Connections.Select(c => c.PrefabId).Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal))
            {
                Entity prefab = inspector.TryResolveStablePrefab(id, out RoadPrefabSelection selection) ? selection.Entity
                    : inspector.TryResolveTrackPrefab(id, out Entity track) ? track : Entity.Null;
                if (prefab == Entity.Null) { ImportLog.Write("outside connections: prefab " + id + " NOT FOUND"); continue; }
                int flagged = 0;
                if (manager.HasBuffer<PrefabSubObject>(prefab))
                {
                    DynamicBuffer<PrefabSubObject> subs = manager.GetBuffer<PrefabSubObject>(prefab, true);
                    for (int k = 0; k < subs.Length; k++)
                        if ((subs[k].m_Flags & Game.Prefabs.SubObjectFlags.RequireOutsideConnection) != 0) flagged++;
                }
                ImportLog.Write("outside connections: prefab " + id + " has " + flagged + " outside connection sub-objects");
            }
        }

        private static string F(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
