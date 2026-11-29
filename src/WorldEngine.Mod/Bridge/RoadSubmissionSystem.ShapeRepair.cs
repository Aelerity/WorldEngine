using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game.Net;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using GameTime = UnityEngine.Time;

namespace WorldEngine.Mod.Bridge
{
    public sealed partial class RoadSubmissionSystem
    {
        private const float ShapeLayerSeconds = 45f;
        private const float ShapePieceSeconds = 1f;
        private const float ShapePreviewSeconds = 0.25f;
        private const int ShapePreviewFrames = 8;

        private enum ShapeRepairKind { Tangent, Narrow, WiderTurn }

        private sealed class ShapeCandidate
        {
            public readonly ShapeRepairKind Kind;
            public readonly RoadSubmission Course;
            public readonly string Note;

            public ShapeCandidate(ShapeRepairKind kind, RoadSubmission course, string note)
            {
                Kind = kind;
                Course = course;
                Note = note;
            }
        }

        private sealed class ShapeJob
        {
            public readonly RoadSubmission Original;
            public readonly string Error;
            public readonly ShapeCandidate[] Candidates;
            public int Next;
            public float Began;

            public ShapeJob(RoadSubmission original, string error, ShapeCandidate[] candidates)
            {
                Original = original;
                Error = error;
                Candidates = candidates;
            }
        }

        private readonly Dictionary<RoadSubmission, int> _shapeAttempts = new();
        private readonly Dictionary<RoadSubmission, RoadPoint> _shapeMarks = new();
        private readonly HashSet<RoadSubmission> _ownShapeErrors = new();
        private readonly Dictionary<int, List<Entity>> _shapePreviewEdges = new();
        private readonly List<(Bezier4x3 Curve, Entity Start, Entity End, bool StartSplit, bool EndSplit)> _shapeCourses = new();
        private readonly List<ShapeJob> _shapeJobs = new();
        private readonly List<RoadSubmission> _shapeOriginals = new();
        private readonly HashSet<RoadSubmission> _shapeWholeBeforeSplit = new();
        private readonly int[] _shapeRescued = new int[3];
        private ShapeJob? _shapeJob;
        private ShapeCandidate? _shapeCandidate;
        private int _shapeJobIndex;
        private float _shapeRoundBegan, _shapeElapsed, _shapePreviewBegan;
        private int _shapeForced;

        private static bool InvalidShape(string reason) =>
            reason.StartsWith("the game refused it: ", StringComparison.Ordinal)
            && reason.Substring("the game refused it: ".Length).Replace(RoadsRetry.NeighbourSuffix, string.Empty).Split(new[] { ", " }, StringSplitOptions.None)
                .Contains(Words(nameof(ErrorType.InvalidShape)));

        private float ShapeElapsed => _shapeElapsed + (_shapeOriginals.Count == 0 ? 0f : GameTime.realtimeSinceStartup - _shapeRoundBegan);
        private bool ShapeBudgetAvailable => PreserveRoadTopology && ShapeElapsed < ShapeLayerSeconds && !_stopRequested;
        private bool CollectShapeEdges => _retrying && _forcePreview.Count == 0 && (_shapeCandidate != null || ShapeBudgetAvailable) || CheckForcedCourse;

        private string ShapeRepairSummary => FormattableString.Invariant(
            $"Live shape repairs used {_shapeAttempts.Values.Sum()} previews and rescued {_shapeRescued[0]} by pulling the end tangent, {_shapeRescued[2]} by turning a shallow join and {_shapeRescued[1]} by narrowing. {_shapeForced} pieces were forced for shape. Repair rounds took {ShapeElapsed:0.0} s ({ShapeLayerSeconds:0} s budget).");

        private int ShapeAttempts(RoadSubmission piece)
        {
            _shapeAttempts.TryGetValue(piece, out int tries);
            if (piece != piece.Planned && _shapeAttempts.TryGetValue(piece.Planned, out int wholeTries))
                tries += wholeTries;
            return tries;
        }

        private void ResetShapeRepair()
        {
            _shapeAttempts.Clear();
            _shapeWholeBeforeSplit.Clear();
            _shapeMarks.Clear();
            _shapePreviewEdges.Clear();
            _shapeCourses.Clear();
            ClearShapeRound();
            Array.Clear(_shapeRescued, 0, _shapeRescued.Length);
            _shapeForced = 0;
            _shapeElapsed = 0f;
        }

        private void ClearShapeRound()
        {
            if (_shapeOriginals.Count > 0) _shapeElapsed += GameTime.realtimeSinceStartup - _shapeRoundBegan;
            _shapeOriginals.Clear();
            _shapeJobs.Clear();
            _shapeJobIndex = 0;
            _shapeJob = null;
            _shapeCandidate = null;
        }

        private bool QueueShapeRepairs(List<RoadRefusal> errors)
        {
            if (!ShapeBudgetAvailable || _shapeOriginals.Count != 0) return false;
            float began = GameTime.realtimeSinceStartup;
            foreach (RoadRefusal refusal in errors.OrderBy(r => RepairPriority(r.Submission)))
            {
                RoadSubmission piece = refusal.Submission;
                bool invalid = InvalidShape(refusal.Reason);
                bool canTurn = !refusal.Reason.Contains(Words(nameof(ErrorType.InWater)))
                    && (invalid || refusal.Reason.Contains(Words(nameof(ErrorType.OverlapExisting))));
                if ((!invalid && !canTurn) || _shapeAttempts.ContainsKey(piece)) continue;
                int index = _seeded.IndexOf(piece);
                if (!_shapePreviewEdges.TryGetValue(index, out var edges)) continue;
                var candidates = ShapeCandidates(piece, edges, _shapeCourses[index].Curve, invalid, canTurn).ToArray();
                if (candidates.Length > 0) _shapeJobs.Add(new ShapeJob(piece, refusal.Reason, candidates));
                if (_shapeElapsed + (GameTime.realtimeSinceStartup - began) >= ShapeLayerSeconds) break;
            }
            _shapeRoundBegan = began;
            if (_shapeJobs.Count == 0)
            {
                _shapeElapsed += GameTime.realtimeSinceStartup - began;
                return false;
            }

            // Re-preview the original batch's survivors after repairs, since the live network may have changed.
            _shapeOriginals.AddRange(_batch);
            _batch.Clear();
            Discard();
            return true;
        }

        private IEnumerable<ShapeCandidate> ShapeCandidates(RoadSubmission piece, List<Entity> edges, Bezier4x3 emitted, bool invalid, bool canTurn)
        {
            if (piece.StartEndpoint == piece.EndEndpoint) yield break;
            double startTrim = 0d, endTrim = 0d;
            Entity startEdge = Entity.Null, endEdge = Entity.Null;
            foreach (Entity edge in edges)
            {
                if (!ReadCornerTrim(edge, out Bezier4x3 curve, out double a, out double b)) continue;
                bool start = math.distance(curve.a.xz, emitted.a.xz) <= EdgeMatchMetres;
                bool end = math.distance(curve.d.xz, emitted.d.xz) <= EdgeMatchMetres;
                if (start && (startEdge == Entity.Null || a > startTrim)) { startTrim = a; startEdge = edge; }
                if (end && (endEdge == Entity.Null || b > endTrim)) { endTrim = b; endEdge = edge; }
            }
            bool atStart = _shapeMarks.TryGetValue(piece, out RoadPoint mark)
                ? math.distancesq(Xz(mark), emitted.a.xz) <= math.distancesq(Xz(mark), emitted.d.xz)
                : startTrim >= endTrim;
            if (invalid && PreviewShapeRepair.PullTangent(piece, atStart, NearestPreviewArm(atStart ? startEdge : endEdge, atStart)) is { } tangent)
                yield return new ShapeCandidate(ShapeRepairKind.Tangent, tangent, TangentChange(piece, tangent, atStart));

            if (canTurn && _roadPlan != null && _sourceHighways != null)
            {
                RoadSubmission[] arms = Arms(piece.StartEndpoint).Concat(Arms(piece.EndEndpoint)).Where(s => s != piece).Distinct().ToArray();
                RoadAlternative? turn = _roadPlan.TurnRefusedJoin(piece, atStart, arms, _sourceHighways)
                    ?? _roadPlan.TurnRefusedJoin(piece, !atStart, arms, _sourceHighways);
                if (turn != null) yield return new ShapeCandidate(ShapeRepairKind.WiderTurn, turn.Course, turn.Change);
            }

            if (invalid && _ownShapeErrors.Contains(piece) && _roadPlan?.NarrowForShape(piece) is { } narrower)
                yield return new ShapeCandidate(ShapeRepairKind.Narrow, narrower,
                    FormattableString.Invariant($"uses the narrower {narrower.PrefabId}, {2 * (HalfWidth(piece) - HalfWidth(narrower)):0.#} m narrower"));

            IEnumerable<RoadSubmission> Arms(string endpoint)
            {
                if (_appliedArms.TryGetValue(endpoint, out var placed))
                    foreach (var arm in placed) yield return arm.Piece;
                foreach (RoadSubmission seed in _seeded)
                    if (seed.StartEndpoint == endpoint || seed.EndEndpoint == endpoint) yield return seed;
            }
        }

        private static string TangentChange(RoadSubmission before, RoadSubmission after, bool atStart)
        {
            double move = math.distance(Xz(atStart ? before.Control1 : before.Control2), Xz(atStart ? after.Control1 : after.Control2)) * 4d / 9d;
            return FormattableString.Invariant($"pulls its {(atStart ? "start" : "end")} tangent, moving its course up to {move:0.0} m");
        }

        private RoadPoint? NearestPreviewArm(Entity ownEdge, bool start)
        {
            if (ownEdge == Entity.Null) return null;
            Edge own = EntityManager.GetComponentData<Edge>(ownEdge);
            Entity node = start ? own.m_Start : own.m_End;
            if (node == Entity.Null || !EntityManager.HasBuffer<ConnectedEdge>(node)) return null;
            float2 heading = Away(ownEdge, start);
            float best = 0.5f;
            RoadPoint? nearest = null;
            foreach (ConnectedEdge arm in EntityManager.GetBuffer<ConnectedEdge>(node, true))
            {
                Entity entity = arm.m_Edge;
                if (entity == ownEdge || !EntityManager.HasComponent<Road>(entity)
                    || !EntityManager.HasComponent<Curve>(entity) || EntityManager.HasComponent<Game.Common.Deleted>(entity)
                    || EntityManager.HasComponent<Temp>(entity)
                        && (EntityManager.GetComponentData<Temp>(entity).m_Flags & TempFlags.Delete) != 0) continue;
                Edge edge = EntityManager.GetComponentData<Edge>(entity);
                if (edge.m_Start != node && edge.m_End != node) continue;
                float2 direction = Away(entity, edge.m_Start == node);
                float similarity = math.dot(heading, direction);
                if (similarity <= best) continue;
                best = similarity;
                nearest = new RoadPoint(direction.x, direction.y);
            }
            return nearest;

            float2 Away(Entity entity, bool atStart)
            {
                Bezier4x3 curve = EntityManager.GetComponentData<Curve>(entity).m_Bezier;
                return math.normalizesafe(atStart ? (curve.b - curve.a).xz : (curve.c - curve.d).xz);
            }
        }

        private bool ReadCornerTrim(Entity edge, out Bezier4x3 curve, out double start, out double end)
        {
            curve = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
            start = end = 0d;
            if (!EntityManager.HasComponent<EdgeGeometry>(edge)) return false;
            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
            // GeometrySystem stores the outer corners at the start of m_Start and the end of m_End.
            Bezier4x2 centre = curve.xz;
            MathUtils.Distance(centre, geometry.m_Start.m_Left.a.xz, out float startLeft);
            MathUtils.Distance(centre, geometry.m_Start.m_Right.a.xz, out float startRight);
            MathUtils.Distance(centre, geometry.m_End.m_Left.d.xz, out float endLeft);
            MathUtils.Distance(centre, geometry.m_End.m_Right.d.xz, out float endRight);
            start = MathUtils.Length(MathUtils.Cut(centre, new float2(0f, math.max(startLeft, startRight))));
            end = MathUtils.Length(MathUtils.Cut(centre, new float2(math.min(endLeft, endRight), 1f)));
            return true;
        }

        private void NextShapePreview()
        {
            while (ShapeBudgetAvailable && (_shapeJob != null || _shapeJobIndex < _shapeJobs.Count))
            {
                if (_shapeJob == null)
                {
                    _shapeJob = _shapeJobs[_shapeJobIndex++];
                    _shapeJob.Began = GameTime.realtimeSinceStartup;
                    _shapeAttempts.Add(_shapeJob.Original, 0);
                }
                if (_shapeJob.Next >= _shapeJob.Candidates.Length || GameTime.realtimeSinceStartup - _shapeJob.Began >= ShapePieceSeconds)
                {
                    _shapeJob = null;
                    continue;
                }
                _shapeCandidate = _shapeJob.Candidates[_shapeJob.Next++];
                if (Prefab(_shapeCandidate.Course.PrefabId) == Entity.Null) continue;
                _batch.Add(_shapeCandidate.Course);
                return;
            }
            if (!_stopRequested && _shapeOriginals.Count > 0) _halves.Insert(0, _shapeOriginals.ToList());
            ClearShapeRound();
        }

        private bool ShapePreviewExpired => !ShapeBudgetAvailable || GameTime.realtimeSinceStartup - _shapeJob!.Began >= ShapePieceSeconds
            || GameTime.realtimeSinceStartup - _shapePreviewBegan >= ShapePreviewSeconds;

        private void RejectShapePreview(string reason)
        {
            RoadSubmission original = _shapeJob!.Original;
            FlagRow(original, "shape repair refused", _shapeCandidate!.Note + " (try " + _shapeAttempts[original] + "): " + reason);
            _shapeCandidate = null;
            _batch.Clear();
            Discard();
        }

        private bool CoursePreviewIntact(int index = 0, bool requireMappedCourse = false)
        {
            if (!_shapePreviewEdges.TryGetValue(index, out var sources)) return false;
            var expected = _shapeCourses[index];
            RoadSubmission piece = _batch[index];
            bool widerTurn = _shapeCandidate?.Kind == ShapeRepairKind.WiderTurn;
            var edges = new Dictionary<Entity, (Entity End, Bezier4x3 Curve)>();
            foreach (Entity entity in sources)
            {
                if (PrefabEntity(entity) != Prefab(piece.PrefabId) || !EntityManager.HasComponent<EdgeGeometry>(entity))
                    return false;
                Edge edge = EntityManager.GetComponentData<Edge>(entity);
                if (edges.ContainsKey(edge.m_Start)) return false;
                Bezier4x3 curve = EntityManager.GetComponentData<Curve>(entity).m_Bezier;
                if ((widerTurn || requireMappedCourse) && _roadPlan?.KeepsMappedCourse(piece, Point(curve.a), Point(curve.b), Point(curve.c), Point(curve.d)) != true)
                    return false;
                edges.Add(edge.m_Start, (edge.m_End, curve));
            }

            var beginnings = edges.Where(e => math.distance(e.Value.Curve.a, expected.Curve.a) <= EdgeMatchMetres).ToArray();
            if (beginnings.Length != 1) return false;
            Entity node = beginnings[0].Key;
            if (!MatchesNode(expected.Start, expected.StartSplit, node)
                || math.distance(beginnings[0].Value.Curve.a.xz, Xz(piece.Start)) > PreviewShapeRepair.MaximumMoveMetres)
                return false;
            float3 end = default;
            while (edges.TryGetValue(node, out var edge))
            {
                edges.Remove(node);
                node = edge.End;
                end = edge.Curve.d;
                if ((CheckForcedCourse || widerTurn) && edges.ContainsKey(node) && (!EntityManager.HasComponent<Temp>(node)
                    || EntityManager.GetComponentData<Temp>(node).m_Original != Entity.Null)) return false;
            }
            return edges.Count == 0 && MatchesNode(expected.End, expected.EndSplit, node)
                && math.distance(end, expected.Curve.d) <= EdgeMatchMetres
                && math.distance(end.xz, Xz(piece.End)) <= PreviewShapeRepair.MaximumMoveMetres;

            bool MatchesNode(Entity expected, bool split, Entity actual)
            {
                if (actual == Entity.Null) return false;
                if (!split) return expected == actual || expected == Entity.Null && _forcePreview.Count == 0 && !widerTurn
                    || EntityManager.HasComponent<Temp>(actual) && EntityManager.GetComponentData<Temp>(actual).m_Original == expected;
                if (!EntityManager.HasBuffer<ConnectedEdge>(actual)) return false;
                foreach (ConnectedEdge arm in EntityManager.GetBuffer<ConnectedEdge>(actual, true))
                    if (EntityManager.HasComponent<Temp>(arm.m_Edge))
                    {
                        Temp temp = EntityManager.GetComponentData<Temp>(arm.m_Edge);
                        if (temp.m_Original == expected && (temp.m_Flags & TempFlags.Delete) == 0) return true;
                    }
                return false;
            }
        }

        private void AppliedShapeRepair()
        {
            RoadSubmission original = _shapeJob!.Original;
            ShapeCandidate candidate = _shapeCandidate!;
            string change = candidate.Note + " after " + _shapeAttempts[original] + " shape repair "
                + (_shapeAttempts[original] == 1 ? "try" : "tries");
            _acceptedAlternatives.Add(new RoadAlternative(original, candidate.Course, change));
            _shapeRescued[(int)candidate.Kind]++;
            FlagRow(original, "shape repair accepted", change + "; " + _shapeJob.Error);
            _wholeRetryParts.Remove(original);
            _shapeWholeBeforeSplit.Remove(original);
            _shapeOriginals.Remove(original);
            _shapeJob = null;
            _shapeCandidate = null;
            if (_shapeOriginals.Count == 0)
            {
                _shapeElapsed += GameTime.realtimeSinceStartup - _shapeRoundBegan;
                ClearShapeRound();
            }
        }

    }
}
