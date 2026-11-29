using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    public sealed class RoadServiceStub
    {
        internal RoadServiceStub(IReadOnlyList<RoadSubmission> pieces, string junction, string kind)
        {
            Pieces = pieces;
            Junction = junction;
            Kind = kind;
        }

        public IReadOnlyList<RoadSubmission> Pieces { get; }
        public string Junction { get; }
        public string Kind { get; }

        public bool AllPiecesRefused(ISet<RoadSubmission> pending, ISet<RoadSubmission> confirmed, ISet<RoadSubmission> blocked)
            => Pieces.All(p => pending.Contains(p) && confirmed.Contains(p) && !blocked.Contains(p));
    }

    internal static class GroundRoadRecovery
    {
        private const double StubLimitMetres = 30;

        internal static bool Ground(RoadSubmission road) => road.Level == 0 && road.StartElevationMetres == 0
            && road.EndElevationMetres == 0 && road.TramTracks == RoadTramTracks.None && road.StartEndpoint != road.EndEndpoint;

        internal static double Angle(RoadSubmission a, RoadSubmission b, string node)
        {
            double Heading(RoadSubmission p)
            {
                bool start = p.StartEndpoint == node;
                RoadPoint origin = start ? p.Start : p.End;
                foreach (RoadPoint point in start ? new[] { p.Control1, p.Control2, p.End } : new[] { p.Control2, p.Control1, p.Start })
                    if (!point.Equals(origin)) return Math.Atan2(point.Z - origin.Z, point.X - origin.X);
                return double.NaN;
            }
            double d = Heading(a) - Heading(b);
            return Math.Abs(Math.Atan2(Math.Sin(d), Math.Cos(d))) * 180 / Math.PI;
        }

        internal static bool NearJoin(RoadSubmission road, string endpoint, RoadPoint mark) =>
            StreetScores.Distance(road.StartEndpoint == endpoint ? road.Start : road.End, mark) <= 20;

        internal static IReadOnlyDictionary<RoadSubmission, RoadServiceStub> ServiceStubs(RoadsPlan plan)
        {
            var result = new Dictionary<RoadSubmission, RoadServiceStub>();
            if (plan.SourceDataset is not { } dataset || plan.SourceGraph is not { } graph || plan.SourceContext is not { } context) return result;
            var ways = dataset.Ways.Where(w => w.Semantics.Highway.Length > 0 || w.Semantics.Railway.Length > 0).ToArray();
            var occurrences = ways.SelectMany(w => w.OrderedNodeIds.Distinct()).GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());
            var sourceNodes = graph.Nodes.Where(n => n.SourceNodeId.HasValue).ToDictionary(n => n.StableId, n => n.SourceNodeId!.Value);
            var pieces = plan.Submissions.ToLookup(p => p.SourceId, StringComparer.Ordinal);
            var atNode = plan.Submissions.SelectMany(p => SubmissionBatches.Endpoints(p).Select(id => (id, p)))
                .ToLookup(p => p.id, p => p.p, StringComparer.Ordinal);
            foreach (TransportWay way in ways)
            {
                string service = way.Semantics.Service;
                if (way.Semantics.Highway != "service" || service.Length != 0 && service != "driveway" && service != "parking_aisle"
                    || way.Semantics.Name.Length > 0 || way.Semantics.Reference.Length > 0) continue;
                string source = RoadsLayer.SourceId(way);
                RoadSubmission[] roads = pieces[source].ToArray();
                if (plan.SourceLevels.ContainsKey(source) || roads.Length < 1 || roads.Length > 2
                    || roads.Any(p => !Ground(p) || p.PredictedRefusal != null)
                    || roads.Sum(RoadsFinish.LengthOf) > StubLimitMetres) continue;
                var nodes = way.OrderedNodeIds;
                if (nodes.Count < 2 || nodes[0] == nodes[nodes.Count - 1]) continue;
                long[] attached = nodes.Where(n => occurrences[n] > 1).Distinct().ToArray();
                if (attached.Length != 1 || attached[0] != nodes[0] && attached[0] != nodes[nodes.Count - 1]) continue;
                var points = nodes.Select(n => context.RealToCS2(dataset.GetNode(n).Coordinate)).ToArray();
                double sourceLength = 0;
                for (int i = 1; i < points.Length; i++)
                    sourceLength += StreetScores.Distance(new RoadPoint(points[i - 1].X, points[i - 1].Z), new RoadPoint(points[i].X, points[i].Z));
                if (sourceLength > StubLimitMetres) continue;

                var ends = roads.SelectMany(SubmissionBatches.Endpoints).GroupBy(id => id, StringComparer.Ordinal).ToArray();
                string[] outer = ends.Where(g => g.Count() == 1).Select(g => g.Key).ToArray();
                if (outer.Length != 2 || ends.Any(g => g.Count() == 2 && atNode[g.Key].Count() != 2)) continue;
                long tip = attached[0] == nodes[0] ? nodes[nodes.Count - 1] : nodes[0];
                string? deadEnd = outer.FirstOrDefault(end => atNode[end].Count() == 1
                    && sourceNodes.TryGetValue(end, out long id) && id == tip);
                if (deadEnd == null) continue;
                string junction = outer.First(end => end != deadEnd);
                if (!atNode[junction].Any(p => p.SourceId != source && Ground(p))) continue;
                var stub = new RoadServiceStub(roads, junction, service == "driveway" ? "driveway"
                    : service == "parking_aisle" ? "parking aisle" : "service road");
                foreach (RoadSubmission road in roads) result.Add(road, stub);
            }
            return result;
        }

        public static bool IsShapeOrOverlap(string verdict)
        {
            string[] errors = verdict.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries);
            return errors.Any(e => e == "InvalidShape" || e == "OverlapExisting")
                && errors.All(e => e == "InvalidShape" || e == "OverlapExisting" || e == "ShortDistance");
        }
    }
}
