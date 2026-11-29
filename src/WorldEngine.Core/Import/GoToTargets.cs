using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Import
{
    /// <summary>A place the camera can be sent to: a name, its latitude and longitude, and its map position.</summary>
    public sealed class GoToTarget
    {
        public GoToTarget(string name, double latitude, double longitude, double x, double z, bool diagnostic = false)
        {
            Name = name ?? string.Empty; Latitude = latitude; Longitude = longitude; X = x; Z = z; Diagnostic = diagnostic;
        }

        public string Name { get; }

        /// <summary>A target for finding faults (an open road end); the panel lists it only with the Developer switch "Write the diagnostic tables" on.</summary>
        public bool Diagnostic { get; }
        public double Latitude { get; }
        public double Longitude { get; }

        /// <summary>CS2 metres from the map centre, east.</summary>
        public double X { get; }

        /// <summary>CS2 metres from the map centre, north.</summary>
        public double Z { get; }
    }

    /// <summary>
    /// The quick targets of the panel's Go to row: the map centre, the Import's first few lakes and
    /// rivers, and the first few road ends the game's refusals left open. Positions use the same
    /// projection as every Layer.
    /// </summary>
    public static class GoToTargets
    {
        /// <summary>Lakes, rivers and canals offered at most; open road ends offered at most.</summary>
        public const int WaterTargets = 6, RoadEndTargets = 5;

        /// <summary>Map position (CS2 metres from the centre, x east, z north) of a latitude and longitude for this Import.</summary>
        public static Cs2HorizontalCoordinate ToMap(ImportRequest request, double latitude, double longitude) =>
            Context(request).RealToCS2(new Wgs84Coordinate(latitude, longitude));

        private static MapCoordinateContext Context(ImportRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            return MapCoordinateContext.CreateSquare(request.Centre, request.RealWorldWidthMetres, 0d, request.Scale);
        }

        /// <summary>The map centre, then the largest planned lakes, rivers and canals (one target per feature, on its planned water).</summary>
        public static IReadOnlyList<GoToTarget> Plan(ImportRequest request, WaterPlan? water)
        {
            MapCoordinateContext context = Context(request);
            var targets = new List<GoToTarget> { new GoToTarget("Map centre", request.Centre.LatitudeDegrees, request.Centre.LongitudeDegrees, 0d, 0d) };
            if (water == null) return targets;
            foreach (IGrouping<string, WaterBody> feature in water.Bodies.Where(b => b.Kind != WaterBodyKind.Sea && b.CheckPoints.Count > 0)
                .GroupBy(b => b.Feature, StringComparer.Ordinal).OrderByDescending(g => g.Sum(b => b.PlannedCells)).Take(WaterTargets))
            {
                // The check point nearest the middle of the largest run: on the water, near its middle.
                WaterBody body = feature.OrderByDescending(b => b.CheckPoints.Count).First();
                double mx = body.CheckPoints.Average(p => p.X), mz = body.CheckPoints.Average(p => p.Z);
                WaterCheckPoint at = body.CheckPoints.OrderBy(p => (p.X - mx) * (p.X - mx) + (p.Z - mz) * (p.Z - mz)).First();
                targets.Add(At(context, feature.Key, at.X, at.Z));
            }
            return targets;
        }

        /// <summary>
        /// The targets with the first few open road ends added: endpoints where the plan joins two or
        /// more roads and exactly one was built (see <see cref="RoadsReport.OpenEnds"/>).
        /// </summary>
        public static IReadOnlyList<GoToTarget> WithOpenRoadEnds(IEnumerable<GoToTarget> targets, ImportRequest request, RoadsPlan? roads, IEnumerable<RoadRefusal> refusals)
        {
            var result = (targets ?? throw new ArgumentNullException(nameof(targets))).ToList();
            if (roads == null) return result;
            MapCoordinateContext context = Context(request);
            var refused = new HashSet<RoadSubmission>((refusals ?? throw new ArgumentNullException(nameof(refusals))).Select(r => r.Submission));
            var planned = new Dictionary<string, int>(StringComparer.Ordinal);
            var built = new Dictionary<string, List<(RoadSubmission Road, RoadPoint At)>>(StringComparer.Ordinal);
            var order = new List<string>();
            void Add(RoadSubmission s, string id, RoadPoint p, bool isBuilt)
            {
                if (!planned.ContainsKey(id)) order.Add(id);
                planned[id] = planned.TryGetValue(id, out int n) ? n + 1 : 1;
                if (!isBuilt) return;
                if (!built.TryGetValue(id, out var list)) built[id] = list = new List<(RoadSubmission, RoadPoint)>();
                list.Add((s, p));
            }
            foreach (RoadSubmission s in roads.Submissions)
            {
                bool whole = refused.Contains(s);
                IEnumerable<RoadSubmission> pieces = !whole && s.RetryParts.Any(refused.Contains) ? s.RetryParts : new[] { s };
                foreach (RoadSubmission p in pieces)
                {
                    bool isBuilt = !refused.Contains(p);
                    Add(p, p.StartEndpoint, p.Start, isBuilt);
                    Add(p, p.EndEndpoint, p.End, isBuilt);
                }
            }
            foreach (string id in order.Where(id => planned[id] >= 2 && built.TryGetValue(id, out var b) && b.Count == 1).Take(RoadEndTargets))
            {
                (RoadSubmission road, RoadPoint at) = built[id][0];
                result.Add(At(context, "Open road end on " + (road.Name.Length > 0 ? road.Name : road.Feature), at.X, at.Z, diagnostic: true));
            }
            return result;
        }

        private static GoToTarget At(MapCoordinateContext context, string name, double x, double z, bool diagnostic = false)
        {
            Wgs84Coordinate g = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
            return new GoToTarget(name, g.LatitudeDegrees, g.LongitudeDegrees, x, z, diagnostic);
        }
    }
}
