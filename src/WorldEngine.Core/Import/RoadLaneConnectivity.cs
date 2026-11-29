using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Road junctions with only arrivals or only departures in the plan. At least one directional
    /// lane end then lacks a normal connection to another road. Actual warnings are checked on the
    /// game's generated lanes, which also depend on lane types, compositions and turn restrictions.
    /// </summary>
    internal static class RoadLaneConnectivity
    {
        public static IReadOnlyList<(string Endpoint, RoadPoint Position, bool NeedsDeparture, IReadOnlyList<RoadSubmission> Roads)>
            WithoutComplementaryDirection(IReadOnlyList<RoadSubmission> roads, RoadCatalogue catalogue)
        {
            var directions = catalogue.Types.ToDictionary(t => t.PrefabId, Direction, StringComparer.Ordinal);
            var nodes = new Dictionary<string, List<(RoadPoint At, RoadSubmission Road, int Flow)>>(StringComparer.Ordinal);
            foreach (RoadSubmission road in roads)
            {
                directions.TryGetValue(road.PrefabId, out int dir);
                Add(road.StartEndpoint, road.Start, road, dir);
                Add(road.EndEndpoint, road.End, road, -dir);
            }

            var result = new List<(string, RoadPoint, bool, IReadOnlyList<RoadSubmission>)>();
            foreach (var node in nodes)
            {
                var first = node.Value[0];
                if (first.Flow != 0 && node.Value.All(a => a.Flow == first.Flow))
                    result.Add((node.Key, first.At, first.Flow < 0, node.Value.Select(a => a.Road).ToArray()));
            }
            return result;

            void Add(string endpoint, RoadPoint at, RoadSubmission road, int flow)
            {
                if (!nodes.TryGetValue(endpoint, out var arms)) nodes.Add(endpoint, arms = new List<(RoadPoint, RoadSubmission, int)>());
                arms.Add((at, road, flow));
            }
        }

        // Two-way roads and prefabs with unknown car lane direction do not give a definite warning.
        private static int Direction(RoadType type) => !type.OneWay ? 0
            : type.ForwardLanes > 0 && type.BackwardLanes == 0 ? 1
            : type.BackwardLanes > 0 && type.ForwardLanes == 0 ? -1 : 0;
    }
}
