using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>Finds actual course overlaps before accepting a road preview.</summary>
    public sealed class RoadOverlapGuard
    {
        private const double CellMetres = 64d;
        private readonly IReadOnlyDictionary<string, string> _highways;
        private readonly Func<RoadSubmission, double> _halfWidth;
        private readonly Func<RoadSubmission, bool> _hasTrafficInBothDirections;
        private readonly Dictionary<(int, int), List<Course>> _plannedHighways = new();
        private readonly Dictionary<(int, int), List<Course>> _placedStreets = new();
        private readonly HashSet<RoadSubmission> _indexed = new();
        private readonly Dictionary<string, List<RoadSubmission>> _placedBySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, RoadPoint>> _plannedEnds = new(StringComparer.Ordinal);

        public RoadOverlapGuard(RoadsPlan plan, IReadOnlyDictionary<string, string> highways, Func<RoadSubmission, double> halfWidth)
            : this(plan, highways, halfWidth, road => plan.AlternativePlanner?.HasTrafficInBothDirections(road) == true)
        {
        }

        internal RoadOverlapGuard(RoadsPlan plan, IReadOnlyDictionary<string, string> highways, Func<RoadSubmission, double> halfWidth,
            Func<RoadSubmission, bool> hasTrafficInBothDirections)
        {
            _highways = highways;
            _halfWidth = halfWidth;
            _hasTrafficInBothDirections = hasTrafficInBothDirections;
            foreach (RoadSubmission road in plan.Submissions)
            {
                if (Cuttings.Carries(HighwayOf(road))) Add(_plannedHighways, road);
                if (!_plannedEnds.TryGetValue(road.SourceId, out var ends)) _plannedEnds.Add(road.SourceId, ends = new(StringComparer.Ordinal));
                ends[road.StartEndpoint] = road.Start;
                ends[road.EndEndpoint] = road.End;
            }
        }

        public void RememberPlaced(RoadSubmission road)
        {
            Add(Cuttings.Carries(HighwayOf(road)) ? _plannedHighways : _placedStreets, road);
            if (!_placedBySource.TryGetValue(road.SourceId, out var placed)) _placedBySource.Add(road.SourceId, placed = new());
            placed.Add(road);
        }

        /// <summary>Highways reserve their planned course even if the street is previewed first.
        /// For an overlap or clearance refusal, also check streets already placed.</summary>
        public RoadSubmission? Conflict(RoadSubmission road, bool checkPlacedStreets, Func<RoadSubmission, RoadPoint, double, double> height,
            bool keepGroundConnection = false)
        {
            string highway = HighwayOf(road);
            if (Cuttings.Carries(highway)) return null;
            bool link = IsLink(highway);
            bool hasPlacedStretch = _placedBySource.ContainsKey(road.SourceId);
            bool canOmit = RoadsRetry.CanOmitOverlap(highway, hasPlacedStretch);
            if (!canOmit && !link) return null;
            var course = new Course(road, _halfWidth(road));
            var seen = new HashSet<Course>();
            return Find(_plannedHighways) ?? (checkPlacedStreets ? Find(_placedStreets) : null);

            RoadSubmission? Find(Dictionary<(int, int), List<Course>> index)
            {
                foreach (var cell in Cells(course))
                    if (index.TryGetValue(cell, out var candidates))
                        foreach (Course other in candidates)
                        {
                            if (!course.Intersects(other) || road.SourceId == other.Road.SourceId || !seen.Add(other)) continue;
                            string neighbour = HighwayOf(other.Road);
                            if (keepGroundConnection && road.Level == 0 && other.Road.Level == 0
                                && neighbour != "motorway" && neighbour != "motorway_link") continue;
                            if (!RoadsRetry.CanYield(highway, neighbour)
                                || !canOmit && !(link && highway == neighbour + "_link" && ParentConnects(road, other.Road))) continue;
                            if (Overlaps(course, other, link || IsLink(neighbour), height)) return other.Road;
                        }
                return null;
            }
        }

        private string HighwayOf(RoadSubmission road) =>
            _highways.TryGetValue(road.SourceId, out string? highway) ? highway : string.Empty;

        private static bool IsLink(string highway) => highway.EndsWith("_link", StringComparison.Ordinal);

        private bool ParentConnects(RoadSubmission link, RoadSubmission parent)
        {
            if (!_placedBySource.TryGetValue(parent.SourceId, out var pieces)) return false;
            var reached = new HashSet<string>(StringComparer.Ordinal) { link.StartEndpoint };
            int before;
            do
            {
                before = reached.Count;
                foreach (RoadSubmission part in pieces)
                {
                    if (!_hasTrafficInBothDirections(part)) continue;
                    if (reached.Contains(part.StartEndpoint)) reached.Add(part.EndEndpoint);
                    if (reached.Contains(part.EndEndpoint)) reached.Add(part.StartEndpoint);
                }
            } while (reached.Count > before && !reached.Contains(link.EndEndpoint));
            return reached.Contains(link.EndEndpoint);
        }

        private void Add(Dictionary<(int, int), List<Course>> index, RoadSubmission road)
        {
            if (!_indexed.Add(road)) return;
            var course = new Course(road, _halfWidth(road));
            foreach (var cell in Cells(course))
            {
                if (!index.TryGetValue(cell, out var list)) index.Add(cell, list = new List<Course>());
                list.Add(course);
            }
        }

        private static IEnumerable<(int, int)> Cells(Course course)
        {
            for (int x = Cell(course.Bounds.MinX); x <= Cell(course.Bounds.MaxX); x++)
                for (int z = Cell(course.Bounds.MinZ); z <= Cell(course.Bounds.MaxZ); z++)
                    yield return (x, z);
        }

        private static int Cell(double value) => (int)Math.Floor(value / CellMetres);

        private bool Overlaps(Course course, Course other, bool linkJunction,
            Func<RoadSubmission, RoadPoint, double, double> height)
        {
            RoadSubmission road = course.Road, neighbour = other.Road;
            double reach = course.HalfWidth + other.HalfWidth;
            var ends = new List<RoadPoint>(2);
            if (road.StartEndpoint == neighbour.StartEndpoint || road.StartEndpoint == neighbour.EndEndpoint) ends.Add(road.Start);
            if (road.EndEndpoint == neighbour.StartEndpoint || road.EndEndpoint == neighbour.EndEndpoint) ends.Add(road.End);
            if (linkJunction && _plannedEnds.TryGetValue(road.SourceId, out var ownEnds)
                && _plannedEnds.TryGetValue(neighbour.SourceId, out var otherEnds))
                ends.AddRange(ownEnds.Where(e => otherEnds.ContainsKey(e.Key)).Select(e => e.Value));
            // A fitted or retried piece can stop short of the link's real junction node.
            double junctionReach = reach + (linkJunction ? StreetScores.MaximumEndMove : 0d);
            RoadPoint[] ownPoints = course.Points, otherPoints = other.Points;
            double run = 0, clear = 0, longestClear = 0;
            bool conflict = false;
            bool previous = false;
            for (int i = 0; i < ownPoints.Length; i++)
            {
                RoadPoint at = ownPoints[i];
                double t = i / (double)(ownPoints.Length - 1);
                bool near = NearestAcross(at, otherPoints, reach, out RoadPoint across, out double u);
                // At a shared endpoint the normal junction trim owns the road surfaces.
                bool atJunction = near && ends.Exists(end => StreetScores.Distance(at, end) <= junctionReach
                    && StreetScores.Distance(across, end) <= junctionReach);
                double gap = near && !atJunction ? height(road, at, t) - height(neighbour, across, u) : 0d;
                bool sameLevel = near && !atJunction && RoadsRetry.SameOverlapLevel(road.Level, neighbour.Level, gap);
                double step = i == 0 ? 0 : StreetScores.Distance(ownPoints[i - 1], at);
                run = sameLevel && previous ? run + step : 0;
                conflict |= run >= Clearance.SampleMetres;
                clear = !sameLevel && !previous ? clear + step : 0;
                longestClear = Math.Max(longestClear, clear);
                previous = sameLevel;
            }
            // Whole courses with retry parts can be set aside for those parts. A single part
            // with a buildable clear stretch stays on the forcing path rather than losing it.
            return conflict && (RoadsRetry.YieldRank(HighwayOf(road)) >= RoadsRetry.ServiceYieldRank || road.RetryParts.Count > 0
                || longestClear + RoadsRetry.LengthToleranceMetres < Math.Max(road.MinimumLengthMetres, Clearance.SampleMetres));
        }

        private static bool NearestAcross(RoadPoint point, RoadPoint[] line, double reach, out RoadPoint across, out double t)
        {
            double best = reach * reach;
            across = default;
            t = -1d;
            bool beyondEnd = false;
            for (int i = 0; i + 1 < line.Length; i++)
            {
                RoadPoint a = line[i], b = line[i + 1];
                double dx = b.X - a.X, dz = b.Z - a.Z, lengthSquared = dx * dx + dz * dz;
                if (lengthSquared == 0) continue;
                double u = ((point.X - a.X) * dx + (point.Z - a.Z) * dz) / lengthSquared;
                bool beyond = i == 0 && u < 0 || i == line.Length - 2 && u > 1;
                u = Math.Max(0, Math.Min(1, u));
                RoadPoint q = new RoadPoint(a.X + u * dx, a.Z + u * dz);
                double x = point.X - q.X, z = point.Z - q.Z, d = x * x + z * z;
                if (d >= best) continue;
                best = d;
                across = q;
                t = (i + u) / (line.Length - 1);
                beyondEnd = beyond;
            }
            return t >= 0 && !beyondEnd;
        }

        private sealed class Course
        {
            private RoadPoint[]? _points;
            public readonly RoadSubmission Road;
            public readonly double HalfWidth;
            public readonly (double MinX, double MinZ, double MaxX, double MaxZ) Bounds;

            public Course(RoadSubmission road, double halfWidth)
            {
                Road = road;
                HalfWidth = halfWidth;
                Bounds = RoadsFinish.Bounds(road, halfWidth);
            }

            public RoadPoint[] Points
            {
                get
                {
                    if (_points != null) return _points;
                    int count = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(Road) / Clearance.SampleMetres));
                    _points = new RoadPoint[count + 1];
                    for (int i = 0; i <= count; i++) _points[i] = RoadsFinish.PointAt(Road, i / (double)count);
                    return _points;
                }
            }

            public bool Intersects(Course other) => Bounds.MinX <= other.Bounds.MaxX && Bounds.MaxX >= other.Bounds.MinX
                && Bounds.MinZ <= other.Bounds.MaxZ && Bounds.MaxZ >= other.Bounds.MinZ;
        }
    }
}
