using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>One replacement course for a piece the game set aside, with its report reason.</summary>
    public sealed class RoadAlternative
    {
        public RoadAlternative(RoadSubmission original, RoadSubmission course, string change)
        {
            Original = original;
            Course = course;
            Change = change;
        }

        public RoadSubmission Original { get; }
        public RoadSubmission Course { get; }
        public string Change { get; }
    }

    /// <summary>Alternatives are tried by rank. Only an applied course removes its original from the fallback.</summary>
    public sealed class RoadAlternativeRounds
    {
        private readonly (RoadSubmission Original, IReadOnlyList<RoadAlternative> Choices)[] _roads;
        private readonly HashSet<RoadSubmission> _pending;
        private readonly HashSet<RoadSubmission> _tried = new HashSet<RoadSubmission>();
        private Dictionary<RoadSubmission, RoadAlternative> _current = new Dictionary<RoadSubmission, RoadAlternative>();

        internal RoadAlternativeRounds(IEnumerable<RoadSubmission> ordered, Func<RoadSubmission, IReadOnlyList<RoadAlternative>> plan)
        {
            _roads = ordered.Distinct().Select(s => (s, plan(s))).ToArray();
            _pending = new HashSet<RoadSubmission>(_roads.Select(r => r.Original));
        }

        public int Number { get; private set; }
        public int Tried => _tried.Count;
        public int Accepted { get; private set; }
        public int StillRefusedCount => _pending.Count;
        public IEnumerable<RoadSubmission> StillRefused => _roads.Select(r => r.Original).Where(_pending.Contains);
        public RoadAlternative this[RoadSubmission course] => _current[course];

        public IReadOnlyList<RoadAlternative> Next()
        {
            RoadAlternative[] batch = _roads.Where(r => _pending.Contains(r.Original) && r.Choices.Count > Number)
                .Select(r => r.Choices[Number]).ToArray();
            if (batch.Length == 0) return batch;
            Number++;
            Accepted = 0;
            _tried.Clear();
            _current = batch.ToDictionary(a => a.Course);
            return batch;
        }

        public void MarkTried(RoadSubmission course) => _tried.Add(course);

        public RoadAlternative Accept(RoadSubmission course)
        {
            RoadAlternative alternative = _current[course];
            if (!_pending.Remove(alternative.Original))
                throw new InvalidOperationException("This road already has an applied alternative.");
            Accepted++;
            return alternative;
        }
    }

    internal sealed class RoadAlternativePlanner
    {
        private readonly RoadsPlan _plan;
        private readonly Dictionary<string, RoadType> _types;
        private readonly Func<RoadSubmission, IEnumerable<RoadType>> _choices;
        private readonly Func<RoadSubmission, bool> _protected;
        private readonly Func<RoadSubmission, RoadType?>? _vanillaFallback;
        private readonly WaterPlan? _water;
        private readonly double _mapHalfSize;
        private readonly RoadCatalogue _catalogue;
        private readonly Func<double, double, double>? _ground;
        private List<RoadSubmission>? _recoveryNetwork;
        private RaisedShape.Grid? _recoveryGrid;
        private Dictionary<RoadSubmission, int>? _recoveryIndexes;
        private ILookup<string, RoadSubmission>? _shapeBlocks;
        private ILookup<string, Transport.TransportWay>? _mappedWays;
        private readonly Dictionary<string, RoadPoint[]> _mappedCourses = new(StringComparer.Ordinal);
        private RoadRepairWater? _previewWater;

        internal RoadAlternativePlanner(RoadsPlan plan, RoadCatalogue catalogue, Func<RoadSubmission, IEnumerable<RoadType>> choices,
            Func<RoadSubmission, bool> isProtected, WaterPlan? water, double mapSizeMetres, Func<double, double, double>? ground = null,
            Func<RoadSubmission, RoadType?>? vanillaFallback = null)
        {
            _plan = plan;
            _types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            _choices = choices;
            _protected = isProtected;
            _vanillaFallback = vanillaFallback;
            _water = water;
            _mapHalfSize = mapSizeMetres / 2;
            _catalogue = catalogue;
            _ground = ground;
        }

        internal IReadOnlyList<RoadCensusCandidate> Census(IReadOnlyList<RoadCensusRequest> requests, IReadOnlyList<RoadSubmission> placed) =>
            new RoadCensusPlanner(_plan, _catalogue, _choices, _protected, _water, _ground, _mapHalfSize * 2)
                .For(requests, placed, For(requests.Select(r => r.Piece)));

        internal bool HasTrafficInBothDirections(RoadSubmission road) =>
            _types.TryGetValue(road.PrefabId, out RoadType? type) && !type.OneWay && type.ForwardLanes > 0 && type.BackwardLanes > 0;

        internal (bool Forward, bool Backward) TravelDirections(RoadSubmission road) =>
            _types.TryGetValue(road.PrefabId, out RoadType? type) ? (type.ForwardLanes > 0, type.BackwardLanes > 0) : default;

        internal RoadAlternative? TurnRefusedJoin(RoadSubmission piece, bool start, IReadOnlyList<RoadSubmission> arms,
            IReadOnlyDictionary<string, string> highways)
        {
            if (!_types.TryGetValue(piece.PrefabId, out RoadType? type) || !highways.ContainsKey(piece.SourceId)) return null;
            RoadPoint[] mapped = MappedCourse(piece);
            return PreviewShapeRepair.TurnShallowJoin(piece, start, arms, Width, Rank, mapped, candidate =>
            {
                if (!Fits(candidate, type) || !InsideMap(candidate.Control1) || !InsideMap(candidate.Control2)) return false;
                if (_water == null || (!_water.HasSea && !_water.HasInlandWater)) return true;
                _previewWater ??= new RoadRepairWater(_water, _ground ?? ((_, _) => 0d), _plan.Submissions, Width);
                return _previewWater.KeepsFreeboard(piece, candidate);
            });

            double Width(RoadSubmission road) => _types.TryGetValue(road.PrefabId, out RoadType? found) ? found.WidthMeters : 16d;
            int Rank(RoadSubmission road) => highways.TryGetValue(road.SourceId, out string? highway) ? RoadsRetry.YieldRank(highway) : int.MaxValue;
        }

        internal bool KeepsMappedCourse(RoadSubmission piece, RoadCurveFit.Cubic course) =>
            PreviewShapeRepair.WithinMappedCourse(course, MappedCourse(piece));

        private RoadPoint[] MappedCourse(RoadSubmission piece)
        {
            if (_mappedCourses.TryGetValue(piece.SourceId, out RoadPoint[]? mapped)) return mapped;
            var dataset = _plan.SourceDataset ?? _plan.TilesDataset;
            var context = _plan.SourceContext;
            if (dataset == null || context == null) return Array.Empty<RoadPoint>();
            _mappedWays ??= dataset.Ways.ToLookup(RoadsLayer.SourceId, StringComparer.Ordinal);
            var way = _mappedWays[piece.SourceId].FirstOrDefault();
            mapped = way == null ? Array.Empty<RoadPoint>() : way.OrderedNodeIds.Select(id =>
            {
                var p = context.RealToCS2(dataset.GetNode(id).Coordinate);
                return new RoadPoint(p.X, p.Z);
            }).ToArray();
            _mappedCourses.Add(piece.SourceId, mapped);
            return mapped;
        }

        internal RoadSubmission? NarrowForShape(RoadSubmission piece)
        {
            if (piece != piece.Planned || piece.Level != 0 || piece.StartEndpoint == piece.EndEndpoint || _protected(piece)
                || !_types.TryGetValue(piece.PrefabId, out RoadType? current) || current.Highway) return null;
            _shapeBlocks ??= _plan.Submissions.ToLookup(s => s.PieceId, StringComparer.Ordinal);
            // Every curve in a block keeps one type. A retry part cannot change the type of its siblings.
            if (_shapeBlocks[piece.PieceId].Count() != 1 || !_shapeBlocks[piece.PieceId].Contains(piece)) return null;
            foreach (RoadType narrower in RoadsFinish.NarrowerTypes(piece, current, _choices(piece))
                .Where(t => !t.UpgradeOnly && (!current.HasMedian || t.HasMedian)
                    && (piece.TramTracks == RoadTramTracks.None || t.TramTracks == true))
                .OrderBy(t => t.ForwardLanes != current.ForwardLanes || t.BackwardLanes != current.BackwardLanes))
            {
                RoadSubmission course = ShapeRepair.Reshaped(piece, piece.Control1, piece.Control2);
                course.PrefabId = narrower.PrefabId;
                course.MinimumLengthMetres = RoadsCleanup.ConnectedMinimumMeters(narrower);
                if (Fits(course, narrower)) return course;
            }
            return null;
        }

        internal IReadOnlyList<RoadCensusCandidate> GroundRecovery(IReadOnlyList<RoadCensusRequest> refused,
            IReadOnlyList<RoadSubmission> placed, IReadOnlyDictionary<RoadSubmission, RoadServiceStub> serviceStubs)
        {
            var junctions = _plan.Submissions.Where(GroundRoadRecovery.Ground)
                .SelectMany(p => SubmissionBatches.Endpoints(p).Select(id => (id, p)))
                .ToLookup(a => a.id, a => a.p, StringComparer.Ordinal);
            var candidates = refused.Where(r => GroundRoadRecovery.Ground(r.Piece)
                && r.Piece.PredictedRefusal == null && !_protected(r.Piece) && !r.Clearance
                && (serviceStubs.ContainsKey(r.Piece) || r.Mark is RoadPoint mark
                    && SubmissionBatches.Endpoints(r.Piece).Any(id => GroundRoadRecovery.NearJoin(r.Piece, id, mark)
                        && junctions[id].Any(p => p != r.Piece && GroundRoadRecovery.Angle(p, r.Piece, id) < 30))))
                .ToArray();
            if (candidates.Length == 0) return Array.Empty<RoadCensusCandidate>();
            return Census(candidates, placed).GroupBy(c => c.Original).SelectMany(Choices).ToArray();

            IEnumerable<RoadCensusCandidate> Choices(IGrouping<RoadSubmission, RoadCensusCandidate> group)
            {
                RoadSubmission original = group.Key;
                if (!serviceStubs.ContainsKey(original))
                    return group.Take(1).Concat(group.Where(c => (c.Kind == "eased one end" || c.Kind == "eased both ends")
                        && c.Parts[0].PrefabId == original.PrefabId).OrderBy(c => c.HandleMoveMetres));

                // A stub still gets its planned strict retry split before omission.
                var choices = group.Where(c => c.Parts.All(GroundRoadRecovery.Ground));
                if (original.RetryParts.Count == 0) return choices;
                RetryPlan retry = RoadsRetry.SecondPass(new[] { original });
                if (retry.NotHandedOver.Count != 0 || !retry.Parts.All(GroundRoadRecovery.Ground)) return choices;
                return choices.Append(new RoadCensusCandidate(original, retry.Parts.ToArray(), "planned retry split",
                    "uses the planned retry split", 0, 0));
            }
        }

        internal RoadCensusCandidate? GroundJunctionRecovery(RoadSubmission piece, RoadSubmission neighbour, string endpoint, RoadPoint mark)
        {
            if (!GroundRoadRecovery.Ground(piece) || !GroundRoadRecovery.Ground(neighbour)
                || !SubmissionBatches.Endpoints(piece).Contains(endpoint) || !SubmissionBatches.Endpoints(neighbour).Contains(endpoint)
                || !GroundRoadRecovery.NearJoin(piece, endpoint, mark)
                || !(GroundRoadRecovery.Angle(piece, neighbour, endpoint) < 30)) return null;
            var candidate = CensusJunction(piece, neighbour, endpoint).FirstOrDefault(c => c.Kind == "eased neighbour handle");
            if (candidate?.NeighbourReplacement is not { } replacement || !_types.TryGetValue(neighbour.PrefabId, out RoadType? type)
                || !Fits(replacement, type) || !InsideMap(replacement.Control1) || !InsideMap(replacement.Control2)
                || _water != null && GroundJunctionRepair.EntersWater(neighbour, replacement, _water)) return null;
            _recoveryNetwork ??= _plan.Submissions.ToList();
            _recoveryGrid ??= new RaisedShape.Grid(_recoveryNetwork);
            _recoveryIndexes ??= _recoveryNetwork.Select((road, index) => (road, index)).ToDictionary(p => p.road, p => p.index);
            if (!_recoveryIndexes.TryGetValue(neighbour, out int i)) return null;
            var old = new HashSet<int>(_recoveryGrid.Crossings(i, neighbour, _recoveryNetwork));
            return _recoveryGrid.Crossings(i, replacement, _recoveryNetwork).Any(j => !old.Contains(j)) ? null : candidate;
        }

        internal IEnumerable<RoadCensusCandidate> CensusJunction(RoadSubmission piece, RoadSubmission neighbour, string endpoint)
        {
            if (piece.Level != 0 || neighbour.Level != 0 || _protected(piece) || _protected(neighbour)
                || piece.StartEndpoint == piece.EndEndpoint || neighbour.StartEndpoint == neighbour.EndEndpoint
                || !SubmissionBatches.Endpoints(piece).Contains(endpoint) || !SubmissionBatches.Endpoints(neighbour).Contains(endpoint)
                || piece.TramTracks != RoadTramTracks.None || neighbour.TramTracks != RoadTramTracks.None
                || !_types.TryGetValue(piece.PrefabId, out RoadType? pieceType) || !_types.TryGetValue(neighbour.PrefabId, out RoadType? neighbourType))
                yield break;

            RoadType? narrowPiece = Narrower(piece, pieceType), narrowNeighbour = Narrower(neighbour, neighbourType);
            if (narrowPiece != null && narrowNeighbour != null)
            {
                RoadSubmission a = ShapeRepair.Reshaped(piece, piece.Control1, piece.Control2);
                RoadSubmission b = ShapeRepair.Reshaped(neighbour, neighbour.Control1, neighbour.Control2);
                a.PrefabId = narrowPiece.PrefabId;
                b.PrefabId = narrowNeighbour.PrefabId;
                yield return new RoadCensusCandidate(piece, new[] { a }, "both arms narrower",
                    "narrows both arms, including " + neighbour.PieceId + " to " + b.PrefabId, 0,
                    (pieceType.WidthMeters - narrowPiece.WidthMeters + neighbourType.WidthMeters - narrowNeighbour.WidthMeters) / 2, b);
            }

            // Prefer the strongest bounded turn away from the incoming arm.
            var eased = GroundJunctionRepair.EaseHandles(neighbour, endpoint, new[] { piece, neighbour }, neighbourType.WidthMeters, maxHandleMove: 3)
                .OrderByDescending(a => Separation(a.Piece, piece, endpoint)).FirstOrDefault();
            if (eased.Piece != null && Separation(eased.Piece, piece, endpoint) > Separation(neighbour, piece, endpoint) + 0.01)
            {
                RoadSubmission a = ShapeRepair.Reshaped(piece, piece.Control1, piece.Control2);
                yield return new RoadCensusCandidate(piece, new[] { a }, "eased neighbour handle",
                    eased.Measure + " on " + neighbour.PieceId, eased.Move, eased.Move * 4 / 9, eased.Piece);
            }

            RoadType? Narrower(RoadSubmission road, RoadType type) => _choices(road).Where(t => t.WidthMeters < type.WidthMeters
                && t.OneWay == type.OneWay && t.Highway == type.Highway && t.BuildsOnGround && !t.UpgradeOnly
                && RoadsFinish.LengthOf(road) >= Math.Max(t.MinimumEdgeLengthMeters ?? 0, t.WidthMeters / 2))
                .OrderByDescending(t => t.WidthMeters).FirstOrDefault();

            static double Separation(RoadSubmission a, RoadSubmission b, string node)
            {
                double Heading(RoadSubmission p)
                {
                    bool start = p.StartEndpoint == node;
                    RoadPoint origin = start ? p.Start : p.End, handle = start ? p.Control1 : p.Control2;
                    return Math.Atan2(handle.Z - origin.Z, handle.X - origin.X);
                }
                double d = Heading(a) - Heading(b);
                return Math.Abs(Math.Atan2(Math.Sin(d), Math.Cos(d)));
            }
        }

        internal RoadAlternativeRounds For(IEnumerable<RoadSubmission> setAside)
        {
            var pieces = _plan.Submissions.ToList();
            var atEnd = pieces.SelectMany(p => SubmissionBatches.Endpoints(p).Select(id => (id, p))).ToLookup(a => a.id, a => a.p);
            var indexes = pieces.Select((piece, i) => (piece, i)).ToDictionary(a => a.piece, a => a.i);
            RaisedShape.Grid? grid = null;
            return new RoadAlternativeRounds(setAside, Plan);

            IReadOnlyList<RoadAlternative> Plan(RoadSubmission s)
            {
                if (!_types.TryGetValue(s.PrefabId, out RoadType? type))
                    return Array.Empty<RoadAlternative>();
                RoadType? vanilla = type.IsRoadBuilder ? _vanillaFallback?.Invoke(s) : null;
                if (type.IsRoadBuilder && s.SharedStemVanillaPrefab is { } fallback)
                    vanilla = _types[fallback];
                if (vanilla == null && (s.StartEndpoint == s.EndEndpoint || _protected(s))) return Array.Empty<RoadAlternative>();

                string[] ends = SubmissionBatches.Endpoints(s).ToArray();
                bool connected = ends.Any(id => atEnd[id].Count() > 1);
                if (vanilla != null)
                {
                    // The vanilla road can be wider. Keep the course and let the tool validate it.
                    RoadSubmission course = ShapeRepair.Reshaped(s, s.Control1, s.Control2);
                    course.PrefabId = vanilla.PrefabId;
                    course.MinimumLengthMetres = RoadsCleanup.ConnectedMinimumMeters(vanilla) / (connected ? 1 : 2);
                    string change = "uses " + vanilla.PrefabId + " in place of " + type.PrefabId;
                    if (course.TramTracks != RoadTramTracks.None && vanilla.TramTracks != true)
                    {
                        course.TramTracks = RoadTramTracks.None;
                        change += ", without tram tracks";
                    }
                    return new[] { new RoadAlternative(s, course, change) };
                }
                var alternatives = new List<(RoadAlternative Choice, double Offset)>(3);
                foreach (RoadType narrower in RoadsFinish.NarrowerTypes(s, type, _choices(s)))
                {
                    if (narrower.UpgradeOnly || !narrower.BuildsOnGround && (s.Level < 0 || type.BuildsOnGround)
                        || s.TramTracks != RoadTramTracks.None && narrower.TramTracks != true) continue;
                    RoadSubmission course = ShapeRepair.Reshaped(s, s.Control1, s.Control2);
                    course.PrefabId = narrower.PrefabId;
                    course.MinimumLengthMetres = RoadsCleanup.ConnectedMinimumMeters(narrower) / (connected ? 1 : 2);
                    if (!Fits(course, narrower)) continue;
                    string change = FormattableString.Invariant($"uses {narrower.PrefabId} ({narrower.WidthMeters:0.#} m wide) instead of {type.PrefabId} ({type.WidthMeters:0.#} m wide)");
                    alternatives.Add((new RoadAlternative(s, course, change), (type.WidthMeters - narrower.WidthMeters) / 2));
                    break;
                }

                HashSet<int>? oldCrossings = null;
                foreach (string node in ends.Where(id => atEnd[id].Count() > 1))
                    foreach (var (course, measure, move) in GroundJunctionRepair.EaseHandles(s, node, atEnd[node], type.WidthMeters, maxHandleMove: 2).OrderBy(c => c.Move))
                    {
                        if (!Fits(course, type) || !InsideMap(course.Control1) || !InsideMap(course.Control2)) continue;
                        if (s.Level == 0 && _water != null && GroundJunctionRepair.EntersWater(s, course, _water)) continue;
                        int index = indexes[s];
                        grid ??= new RaisedShape.Grid(pieces);
                        oldCrossings ??= new HashSet<int>(grid.Crossings(index, s, pieces));
                        if (grid.Crossings(index, course, pieces).Any(i => !oldCrossings.Contains(i))) continue;
                        string change = (node == s.StartEndpoint ? "at its start, " : "at its end, ") + measure;
                        // One cubic handle contributes at most 4/9 of its displacement to the course.
                        alternatives.Add((new RoadAlternative(s, course, change), move * 4 / 9));
                        break;
                    }
                return alternatives.OrderBy(a => a.Offset).Select(a => a.Choice).ToArray();
            }
        }

        private bool InsideMap(RoadPoint p) => _mapHalfSize <= 0 || Math.Max(Math.Abs(p.X), Math.Abs(p.Z)) <= _mapHalfSize;

        private static bool Fits(RoadSubmission s, RoadType type)
        {
            double length = RoadsFinish.LengthOf(s);
            double slope = type.MaxSlope ?? Bridges.GameSteepestGrade;
            return length + RoadsRetry.LengthToleranceMetres >= s.MinimumLengthMetres
                && RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End) >= type.WidthMeters / 2
                && (s.Level == 0 || slope == 0 || Math.Abs(s.EndHeightMetres - s.StartHeightMetres) <= slope * length);
        }
    }
}
