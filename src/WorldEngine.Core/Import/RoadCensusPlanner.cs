using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    internal sealed partial class RoadCensusPlanner
    {
        private const double CourseToleranceMetres = 2;
        private readonly RoadsPlan _plan;
        private readonly Dictionary<string, RoadType> _types;
        private readonly Func<RoadSubmission, GameShape.Net> _nets;
        private readonly Func<RoadSubmission, IEnumerable<RoadType>> _choices;
        private readonly Func<RoadSubmission, bool> _protected;
        private readonly WaterPlan? _water;
        private readonly Func<double, double, double>? _ground;
        private readonly double _mapHalfSize;

        internal RoadCensusPlanner(RoadsPlan plan, RoadCatalogue catalogue, Func<RoadSubmission, IEnumerable<RoadType>> choices,
            Func<RoadSubmission, bool> isProtected, WaterPlan? water, Func<double, double, double>? ground, double mapSizeMetres)
        {
            _plan = plan;
            _types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            _nets = GameShape.Nets(catalogue, 0.5);
            _choices = choices;
            _protected = isProtected;
            _water = water;
            _ground = ground;
            _mapHalfSize = mapSizeMetres / 2;
        }

        internal IReadOnlyList<RoadCensusCandidate> For(IReadOnlyList<RoadCensusRequest> requests,
            IReadOnlyList<RoadSubmission> placed, RoadAlternativeRounds alternatives)
        {
            var regular = new Dictionary<RoadSubmission, List<RoadAlternative>>();
            for (var round = alternatives.Next(); round.Count > 0; round = alternatives.Next())
                foreach (RoadAlternative alternative in round)
                {
                    if (!regular.TryGetValue(alternative.Original, out var choices))
                        regular.Add(alternative.Original, choices = new List<RoadAlternative>());
                    choices.Add(alternative);
                }
            var occupied = AtNodes(placed);
            var planned = AtNodes(_plan.Submissions);
            var roads = placed.ToList();
            var built = new HashSet<RoadSubmission>(placed.Select(p => p.Planned));
            // Keep planned roads that will arrive in later batches in the crossing guard.
            var network = roads.Concat(_plan.Submissions.Where(s => !built.Contains(s))).ToList();
            var indexes = network.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);
            RaisedShape.Grid? crossingGrid = null, clearanceGrid = null;
            double clearanceReach = _types.Count == 0 ? 0 : _types.Values.Max(t => t.WidthMeters);
            return requests.SelectMany(Plan).ToArray();

            IEnumerable<RoadCensusCandidate> Plan(RoadCensusRequest request)
            {
                RoadSubmission s = request.Piece;
                var original = new RoadCensusCandidate(s, new[] { s }, "original", "original course alone", 0, 0);
                if (!_types.TryGetValue(s.PrefabId, out RoadType? type)
                    || s.StartEndpoint == s.EndEndpoint || _protected(s))
                    return new[] { original };

                bool connected = SubmissionBatches.Endpoints(s).Any(id => planned.TryGetValue(id, out var arms) && arms.Count > 1);
                var candidates = new List<RoadCensusCandidate>();
                var seen = new HashSet<(string, RoadPoint, RoadPoint)>();
                if (regular.TryGetValue(s, out var standard))
                    foreach (RoadAlternative alternative in standard)
                    {
                        string kind = alternative.Course.PrefabId == s.PrefabId ? "eased one end" : "narrower";
                        AddCandidate(alternative.Course, kind, alternative.Change, new[] { alternative.Course });
                    }
                int standardCount = candidates.Count;
                var widths = _choices(s).Where(t => t.PrefabId != type.PrefabId && t.OneWay == type.OneWay && t.Highway == type.Highway
                        && !t.UpgradeOnly && (t.BuildsOnGround || s.Level > 0 && !type.BuildsOnGround)
                        && (s.TramTracks == RoadTramTracks.None || t.TramTracks == true)
                        && (t.WidthMeters < type.WidthMeters || t.WidthMeters <= type.WidthMeters
                            && t.NodeOffsetMeters < type.NodeOffsetMeters))
                    .Distinct().OrderByDescending(t => t.WidthMeters).ToList();
                var narrower = widths.Where(t => t.WidthMeters < type.WidthMeters).ToList();
                var shorterOffset = widths.Where(t => t.NodeOffsetMeters < type.NodeOffsetMeters)
                    .OrderBy(t => t.NodeOffsetMeters).ThenBy(t => t.WidthMeters).FirstOrDefault();
                var selected = new[] { narrower.FirstOrDefault(), narrower.LastOrDefault(), shorterOffset }.OfType<RoadType>().Distinct();
                HashSet<int>? oldCrossings = null;
                bool wasWet = _water != null && Wet(s, type);
                foreach (RoadType target in selected)
                    AddWidth(s, target, null);

                var start = Handles(s.StartEndpoint);
                var end = Handles(s.EndEndpoint);
                foreach (var (course, _) in start.Concat(end))
                    AddShift(course);
                if (narrower.Count != 0)
                    foreach (var (course, _) in start.Concat(end))
                        AddWidth(course, narrower[0], Shift(course));
                foreach (var a in start)
                    foreach (var b in end.Where(b => b.Move == a.Move))
                        AddShift(ShapeRepair.Reshaped(s, a.Piece.Control1, b.Piece.Control2));

                if (s.RetryParts.Count > 0)
                    foreach (double cut in new[] { 0.35, 0.65, 0.5 })
                        if (!s.RetryParts.Any(p => Distance(p.End, RoadsFinish.PointAt(s, cut)) < 1))
                            AddSplit(cut, null, "split", FormattableString.Invariant($"moves the retry split to {cut:P0} along the course"));

                if (wasWet)
                {
                    double length = Distance(s.Start, s.End);
                    double limit = Math.Min(CourseToleranceMetres, type.WidthMeters / 4) / 0.75;
                    if (length > 0.001)
                        foreach (double move in new[] { 1d, 2d, limit }.Where(m => m <= limit).Distinct())
                            foreach (int side in new[] { -1, 1 })
                            {
                                double dx = (s.Start.Z - s.End.Z) * move * side / length;
                                double dz = (s.End.X - s.Start.X) * move * side / length;
                                RoadPoint Move(RoadPoint h) => new RoadPoint(h.X + dx, h.Z + dz);
                                Add(ShapeRepair.Reshaped(s, Move(s.Control1), Move(s.Control2)), type, "dry-ground shift",
                                    FormattableString.Invariant($"shifts its interior to dry ground within {move * 0.75:0.00} m of the mapped course"));
                            }
                }

                if (_ground != null && (request.Clearance || wasWet) && s.Level >= 0)
                {
                    clearanceGrid ??= new RaisedShape.Grid(roads);
                    var nearby = clearanceGrid.Nearby(s, clearanceReach).Select(i => roads[i]).Prepend(s).ToArray();
                    AddGrades(request, type, nearby, request.Clearance, wasWet, AddSplit);
                }

                // Keep the regular alternatives, then cover each change kind and each
                // one-end displacement interval before filling the remaining slots.
                var standardCandidates = candidates.Take(standardCount).ToArray();
                var other = candidates.Skip(standardCount).ToArray();
                var knownKinds = new HashSet<string>(standardCandidates.Select(c => c.Kind), StringComparer.Ordinal);
                var knownGroups = new HashSet<(string, int, double)>(standardCandidates.Select(Group));
                return new[] { original }.Concat(standardCandidates)
                    .Concat(other.Where(c => knownKinds.Add(c.Kind)))
                    .Concat(other.Where(c => knownGroups.Add(Group(c))))
                    .Concat(other).Distinct().Take(RoadCensusCandidate.Limit + 1).ToArray();

                (string, int, double) Group(RoadCensusCandidate a)
                {
                    if (a.Kind != "eased one end") return (a.Kind, 0, 0);
                    int endIndex = a.Parts[0].Control1.Equals(s.Control1) ? 2 : 1;
                    return (a.Kind, endIndex, Math.Ceiling(a.HandleMoveMetres - 1e-6));
                }

                List<(RoadSubmission Piece, double Move)> Handles(string node)
                {
                    var arms = occupied.TryGetValue(node, out var present) && present.Any(p => p != s)
                        ? present : planned.TryGetValue(node, out var expected) ? expected : new List<RoadSubmission>();
                    if (!arms.Any(p => p != s)) return new List<(RoadSubmission, double)>();
                    return (from move in new[] { 1d, 2d, 3d }
                            from option in GroundJunctionRepair.EaseHandles(s, node, arms, type.WidthMeters, maxHandleMove: move)
                            select (option.Piece, move)).ToList();
                }

                double HandleMove(RoadSubmission p) => Math.Max(Distance(p.Control1, s.Control1), Distance(p.Control2, s.Control2));

                string Shift(RoadSubmission course)
                {
                    double a = Distance(course.Control1, s.Control1), b = Distance(course.Control2, s.Control2);
                    string end = a > 0 && b > 0 ? "start and end tangent handles" : a > 0 ? "start tangent handle" : "end tangent handle";
                    return FormattableString.Invariant($"eases its {end} by up to {Math.Max(a, b):0.00} m (within {CourseToleranceMetres:0} m of the mapped course)");
                }

                void AddShift(RoadSubmission c)
                {
                    bool dry = wasWet && !Wet(c, type);
                    string kind = dry ? "dry-ground shift" : c.Control1.Equals(s.Control1) || c.Control2.Equals(s.Control2)
                        ? "eased one end" : "eased both ends";
                    Add(c, type, kind, Shift(c) + (dry ? " onto dry ground" : string.Empty));
                }

                void AddWidth(RoadSubmission c, RoadType target, string? ease)
                {
                    var narrowerCourse = ShapeRepair.Reshaped(s, c.Control1, c.Control2);
                    narrowerCourse.PrefabId = target.PrefabId;
                    narrowerCourse.MinimumLengthMetres = RoadsCleanup.ConnectedMinimumMeters(target) / (connected ? 1 : 2);
                    string note = FormattableString.Invariant($"uses {target.PrefabId} ({target.WidthMeters:0.#} m wide) instead of {type.PrefabId} ({type.WidthMeters:0.#} m wide)");
                    if (target.NodeOffsetMeters < type.NodeOffsetMeters)
                        note += FormattableString.Invariant($", with a shorter node offset ({target.NodeOffsetMeters:0.##} m instead of {type.NodeOffsetMeters:0.##} m)");
                    string kind = ease != null ? "narrower and eased" : target == shorterOffset && target != narrower.FirstOrDefault() && target != narrower.LastOrDefault()
                        ? "shorter node offset" : narrower.Count > 1 && target == narrower.Last() ? "narrowest" : "narrower";
                    Add(narrowerCourse, target, kind,
                        ease == null ? note : note + " and " + ease);
                }

                void Add(RoadSubmission c, RoadType target, string kind, string change)
                {
                    bool moved = HandleMove(c) > 1e-6;
                    if (!moved && c.PrefabId == s.PrefabId) return;
                    if (!Fits(c, target) || !InsideMap(c.Control1) || !InsideMap(c.Control2)) return;
                    // The two interior Bernstein weights sum to at most 3/4.
                    double bound = c.Control1.Equals(s.Control1) || c.Control2.Equals(s.Control2) ? 4d / 9 : 0.75;
                    if (HandleMove(c) * bound > Math.Min(CourseToleranceMetres, target.WidthMeters / 4) + 1e-6) return;
                    if (kind == "dry-ground shift" && Wet(c, target)) return;
                    if (moved)
                    {
                        if (s.Level == 0 && _water != null && GroundJunctionRepair.EntersWater(s, c, _water)) return;
                        int index = indexes[s];
                        crossingGrid ??= new RaisedShape.Grid(network);
                        oldCrossings ??= new HashSet<int>(crossingGrid.Crossings(index, s, network));
                        if (crossingGrid.Crossings(index, c, network).Any(i => !oldCrossings.Contains(i))) return;
                    }
                    AddCandidate(c, kind, change, new[] { c });
                }

                void AddCandidate(RoadSubmission course, string kind, string change, RoadSubmission[] parts, double gradeChange = 0)
                {
                    if (parts.Length == 1 && !seen.Add((course.PrefabId, course.Control1, course.Control2))) return;
                    RoadType target = _types[course.PrefabId];
                    double handleMove = HandleMove(course);
                    double bound = course.Control1.Equals(s.Control1) || course.Control2.Equals(s.Control2) ? 4d / 9 : 0.75;
                    double changeMetres = Math.Max(gradeChange, handleMove * bound
                        + Math.Abs(type.WidthMeters - target.WidthMeters) / 2
                        + Math.Abs((type.NodeOffsetMeters ?? 0.5) - (target.NodeOffsetMeters ?? 0.5)));
                    candidates.Add(new RoadCensusCandidate(s, parts, kind, change, handleMove, changeMetres));
                }

                void AddSplit(double cut, double? height, string kind, string change)
                {
                    string join = "alternative:" + s.PieceId + ":" + s.StartEndpoint + ":" + s.EndEndpoint;
                    RoadSubmission a = RoadsFinish.Segment(s, 0, cut, s.StartEndpoint, join, _ground);
                    RoadSubmission b = RoadsFinish.Segment(s, cut, 1, join, s.EndEndpoint, _ground);
                    // The game joins new course ends at equal float positions in a preview.
                    // Keep an internal split clear of every existing or planned endpoint.
                    crossingGrid ??= new RaisedShape.Grid(network);
                    bool AtJoin(RoadPoint p) => (float)p.X == (float)a.End.X && (float)p.Z == (float)a.End.Z;
                    if (crossingGrid.Nearby(a, 0).Any(i => AtJoin(network[i].Start) || AtJoin(network[i].End))) return;
                    double minimum = RoadsCleanup.ConnectedMinimumMeters(type);
                    foreach (var part in new[] { a, b })
                    {
                        part.RetryOf = s;
                        part.TramTracks = s.TramTracks;
                        part.MinimumLengthMetres = minimum;
                    }
                    if (height.HasValue)
                    {
                        double GroundAt(RoadPoint p) => _ground!(p.X, p.Z);
                        a.Level = b.Level = s.Level != 0 ? s.Level : kind == "cutting" ? -1 : 1;
                        a.StartHeightMetres = Height(s, 0, GroundAt(s.Start));
                        b.EndHeightMetres = Height(s, 1, GroundAt(s.End));
                        a.EndHeightMetres = b.StartHeightMetres = height.Value;
                        a.EndElevationMetres = b.StartElevationMetres = height.Value - GroundAt(a.End);
                    }
                    if (!Fits(a, type) || !Fits(b, type)) return;
                    var course = ShapeRepair.Reshaped(s, s.Control1, s.Control2);
                    double gradeChange = height.HasValue ? Math.Abs(height.Value - Height(s, cut, _ground!(a.End.X, a.End.Z))) : 0;
                    AddCandidate(course, kind, change, new[] { a, b }, gradeChange);
                }
            }
        }

        private static Dictionary<string, List<RoadSubmission>> AtNodes(IEnumerable<RoadSubmission> roads) =>
            roads.SelectMany(p => SubmissionBatches.Endpoints(p).Select(id => (id, p)))
                .GroupBy(a => a.id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(a => a.p).ToList(), StringComparer.Ordinal);

        private bool Wet(RoadSubmission s, RoadType type)
        {
            if (s.Level < 0) return false;
            int n = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / 2));
            for (int i = 0; i <= n; i++)
                if (BridgeEmbankments.WetAcross(s, _water!, type.WidthMeters, i / (double)n)) return true;
            return false;
        }

        private bool InsideMap(RoadPoint p) => _mapHalfSize <= 0 || Math.Max(Math.Abs(p.X), Math.Abs(p.Z)) <= _mapHalfSize;
        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static bool Fits(RoadSubmission s, RoadType type)
        {
            double length = RoadsFinish.LengthOf(s);
            double slope = type.MaxSlope ?? Bridges.GameSteepestGrade;
            return length + RoadsRetry.LengthToleranceMetres >= s.MinimumLengthMetres
                && RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End) >= type.WidthMeters / 2
                && (s.Level == 0 || Math.Abs(s.EndHeightMetres - s.StartHeightMetres) <= slope * length);
        }
    }
}
