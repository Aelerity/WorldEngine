using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Import
{
    internal static class Highways
    {
        internal static void Classify(CanonicalTransportGraph graph, TransportDataset data, MapCoordinateContext context,
            IReadOnlyDictionary<long, TransportWay> ways, IReadOnlyDictionary<string, CarriagewayFacts> facts)
        {
            var sourceIds = ways.ToDictionary(e => e.Key, e => RoadsLayer.SourceId(e.Value));
            var signals = new HashSet<long>(data.Nodes.Where(n => n.Tags.Any(t => t.Key == "highway" && t.Value == "traffic_signals")
                && !n.Tags.Any(t => t.Key == "traffic_signals" && t.Value != "signal")).Select(n => n.OsmNodeId));
            var connected = graph.Edges.Where(e => sourceIds.TryGetValue(e.SourceWayId, out var id) && facts.ContainsKey(id))
                .SelectMany(e => new[] { (e.FromNodeId, Edge: e), (e.ToNodeId, Edge: e) }).ToLookup(x => x.Item1, x => x.Edge, StringComparer.Ordinal);
            CarriagewayFacts Facts(TransportGraphEdge e) => facts[sourceIds[e.SourceWayId]];
            var streetTrunks = new HashSet<long>();
            var controlled = new HashSet<long>(ways.Values.Where(w => w.Semantics.Highway == "trunk"
                && w.Tags.Any(t => (t.Key == "expressway" || t.Key == "motorroad") && t.Value == "yes")).Select(w => w.OsmWayId));
            var signedAccess = new HashSet<string>(controlled.Select(id => sourceIds[id]), StringComparer.Ordinal);
            var rampAccess = new HashSet<long>();
            foreach (TransportGraphNode node in graph.Nodes)
            {
                var arms = connected[node.StableId].ToArray();
                var trunksHere = arms.Where(e => Facts(e).Class == RoadClass.Trunk && !Facts(e).Link).ToArray();
                if (trunksHere.Length == 0) continue;
                bool atGrade = node.SourceNodeId.HasValue && signals.Contains(node.SourceNodeId.Value)
                    || arms.Any(e => Facts(e).Class > RoadClass.Trunk && !Facts(e).Link && !Facts(e).Grade);
                if (atGrade)
                    foreach (var trunk in trunksHere.Where(e => !Facts(e).Grade)) streetTrunks.Add(trunk.SourceWayId);
                if (arms.Any(e => Facts(e).Link && Facts(e).Class <= RoadClass.Trunk))
                    foreach (var trunk in trunksHere) rampAccess.Add(trunk.SourceWayId);
            }

            bool Eligible(TransportGraphEdge e) => Facts(e).Class == RoadClass.Trunk && !streetTrunks.Contains(e.SourceWayId)
                && (e.Oneway == TransportOnewayDirection.Forward || e.Oneway == TransportOnewayDirection.Reverse);
            var oneWay = graph.Edges.Where(e => sourceIds.TryGetValue(e.SourceWayId, out var id) && facts.TryGetValue(id, out var f)
                    && (f.Class < RoadClass.Trunk || Eligible(e)))
                .Select(e =>
                {
                    bool reverse = e.Oneway == TransportOnewayDirection.Reverse;
                    string start = reverse ? e.ToNodeId : e.FromNodeId, end = reverse ? e.FromNodeId : e.ToNodeId;
                    RoadPoint a = Point(start), b = Point(end);
                    return (Edge: e, Road: new RoadSubmission("", sourceIds[e.SourceWayId], e.StableId, "",
                        start, end, a, new RoadPoint((2 * a.X + b.X) / 3, (2 * a.Z + b.Z) / 3),
                        new RoadPoint((a.X + 2 * b.X) / 3, (a.Z + 2 * b.Z) / 3), b, e.PrimaryName));
                }).ToArray();
            var eligiblePairs = oneWay.Where(p => Facts(p.Edge).Class == RoadClass.Trunk && !Facts(p.Edge).Link).ToArray();
            var trunkWays = eligiblePairs.ToDictionary(p => p.Road, p => p.Edge.SourceWayId);
            var trunks = eligiblePairs.Select(p => p.Road).ToArray();
            var paired = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (a, b) in StreetScores.ParallelOverlaps(trunks, _ => 35))
            {
                if (a.SourceId == b.SourceId || facts[a.SourceId].Level != facts[b.SourceId].Level || !SameRoute(a, b)) continue;
                if ((a.End.X - a.Start.X) * (b.End.X - b.Start.X) + (a.End.Z - a.Start.Z) * (b.End.Z - b.Start.Z) >= 0) continue;
                if (StreetScores.ParallelOverlapMetres(a, b, 35, 35, 20) < 20) continue;
                paired.Add(a.SourceId);
                paired.Add(b.SourceId);
                if (controlled.Contains(trunkWays[a]) || controlled.Contains(trunkWays[b])
                    || rampAccess.Contains(trunkWays[a]) && rampAccess.Contains(trunkWays[b]))
                    facts[a.SourceId].DividedTrunk = facts[b.SourceId].DividedTrunk = true;
            }

            var roads = oneWay.Select(p => p.Road).ToArray();
            var ends = roads.SelectMany(p => new[] { (Id: p.StartEndpoint, Road: p), (Id: p.EndEndpoint, Road: p) })
                .ToLookup(p => p.Id, p => p.Road, StringComparer.Ordinal);
            var bySource = roads.ToLookup(p => p.SourceId, StringComparer.Ordinal);
            var queue = new Queue<RoadSubmission>(roads.Where(p => facts[p.SourceId].Highway));
            while (queue.Count > 0)
            {
                RoadSubmission p = queue.Dequeue();
                foreach (string end in new[] { p.StartEndpoint, p.EndEndpoint })
                {
                    foreach (RoadSubmission q in ends[end])
                    {
                        CarriagewayFacts next = facts[q.SourceId];
                        if (next.Highway || (p.StartEndpoint == end) == (q.StartEndpoint == end)) continue;
                        if (!next.Link && (facts[p.SourceId].Link || !SameRoute(p, q)
                            || !paired.Contains(q.SourceId) && !signedAccess.Contains(q.SourceId))) continue;
                        next.DividedTrunk = true;
                        foreach (RoadSubmission piece in bySource[q.SourceId]) queue.Enqueue(piece);
                    }
                }
            }

            RoadPoint Point(string id)
            {
                var p = context.LocalToCS2(graph.GetNode(id).Coordinate);
                return new RoadPoint(p.X, p.Z);
            }

            bool SameRoute(RoadSubmission a, RoadSubmission b)
            {
                string x = facts[a.SourceId].Reference, y = facts[b.SourceId].Reference;
                if (x.Length != 0 && y.Length != 0) return x == y;
                return a.Name.Length == 0 || b.Name.Length == 0 || a.Name == b.Name;
            }
        }

        internal static bool AllowsType(CarriagewayFacts facts, RoadType type) =>
            !facts.Highway || !type.OneWay || !facts.Lanes.HasValue
            || (type.ForwardLanes ?? 0) >= facts.Lanes.Value - 1;
    }
}
