using System;
using System.Collections.Generic;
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

namespace WorldEngine.Mod.Bridge
{
    public sealed partial class RoadSubmissionSystem
    {
        private readonly Dictionary<RoadSubmission, RetryPlan> _wholeRetryParts = new();
        private RoadOverlapGuard? _overlapGuard;
        private bool CheckForcedCourse => _forcePreview.Count > 0 && (PreserveRoadTopology || _forcePreview.Keys.All(AnchoredRailContinuation));
        private readonly Dictionary<Entity, (Edge Edge, Entity Prefab, Bezier4x3 Curve, TempFlags Flags)> _forcedNeighbours = new();
        private readonly Dictionary<string, HashSet<(RoadSubmission Piece, string Site)>> _retryErrorsBySite = new(StringComparer.Ordinal);

        private void CheckRoadOverlaps(List<RoadRefusal> errors)
        {
            if (_overlapGuard == null) return;
            TerrainHeightData terrain = default;
            foreach (RoadSubmission piece in _batch)
            {
                _forcePreview.TryGetValue(piece, out string? refusal);
                RoadSubmission? conflict = _overlapGuard.Conflict(piece, refusal != null && RoadsRetry.CollisionRefusal(refusal), Height);
                if (conflict != null && _batch.Count == 1 && refusal?.Contains("overlap existing") == true
                    && piece == piece.Planned && piece.Level == 0 && _directedContinuations?.Contains(piece) == true
                    && KnownNode(piece.StartEndpoint) != Entity.Null && KnownNode(piece.EndEndpoint) != Entity.Null
                    && CoursePreviewIntact(requireMappedCourse: true) && TurnKeepsNeighbours())
                    conflict = _overlapGuard.Conflict(piece, true, Height, keepGroundConnection: true);
                if (conflict == null) continue;
                string reason = "this stretch would run at the same height as " + conflict.Feature + " outside a planned junction";
                errors.Add(new RoadRefusal(piece, refusal == null ? reason : refusal + "; " + reason));
                _ownErrors.Add(piece);
            }

            double Height(RoadSubmission piece, RoadPoint at, double t)
            {
                if (!terrain.isCreated) terrain = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
                if (piece.Level == 0) return Ground(ref terrain, at).y;
                double start = Ground(ref terrain, piece.Start).y + piece.StartElevationMetres;
                double end = Ground(ref terrain, piece.End).y + piece.EndElevationMetres;
                return start + (end - start) * t;
            }
        }

        private bool ForcedNeighboursIntact()
        {
            const TempFlags destructive = TempFlags.Delete | TempFlags.Replace | TempFlags.Combine;
            if (!_forcedNeighbours.Values.Any(n => (n.Flags & destructive) != 0)) return true;
            var replacements = new Dictionary<Entity, List<(Entity Start, Entity End)>>();
            using (NativeArray<Entity> previewEdges = _tempEdges.ToEntityArray(Allocator.Temp))
                foreach (Entity preview in previewEdges)
                {
                    Temp temp = EntityManager.GetComponentData<Temp>(preview);
                    if (!_forcedNeighbours.TryGetValue(temp.m_Original, out var before) || (temp.m_Flags & (TempFlags.Delete | TempFlags.Cancel)) != 0
                        || PrefabEntity(preview) != before.Prefab) continue;
                    Edge edge = EntityManager.GetComponentData<Edge>(preview);
                    if (!replacements.TryGetValue(temp.m_Original, out var chain)) replacements.Add(temp.m_Original, chain = new());
                    chain.Add((OriginalNode(edge.m_Start), OriginalNode(edge.m_End)));
                }
            return _forcedNeighbours.All(p => (p.Value.Flags & destructive) == 0
                || replacements.TryGetValue(p.Key, out var chain) && Connects(chain, p.Value.Edge));

            Entity OriginalNode(Entity node)
            {
                Entity original = EntityManager.HasComponent<Temp>(node) ? EntityManager.GetComponentData<Temp>(node).m_Original : Entity.Null;
                return original == Entity.Null ? node : original;
            }

            static bool Connects(List<(Entity Start, Entity End)> chain, Edge edge)
            {
                Entity node = edge.m_Start;
                while (chain.Count > 0)
                {
                    int next = chain.FindIndex(arm => arm.Start == node);
                    if (next < 0) return false;
                    node = chain[next].End;
                    chain.RemoveAt(next);
                }
                return node == edge.m_End;
            }
        }

        private bool TurnKeepsNeighbours()
        {
            RememberForcedNeighbours();
            try
            {
                const TempFlags destructive = TempFlags.Delete | TempFlags.Replace | TempFlags.Combine;
                if (_forcedNeighbours.Values.Any(n => (n.Flags & destructive) != 0)) return false;
                using (NativeArray<Entity> edges = _tempEdges.ToEntityArray(Allocator.Temp))
                    foreach (Entity entity in edges)
                    {
                        Temp temp = EntityManager.GetComponentData<Temp>(entity);
                        if ((temp.m_Flags & TempFlags.Cancel) != 0 || !_forcedNeighbours.TryGetValue(temp.m_Original, out var before)) continue;
                        if (!EntityManager.HasComponent<Curve>(entity) || PrefabEntity(entity) != before.Prefab) return false;
                        Edge edge = EntityManager.GetComponentData<Edge>(entity);
                        if (!SameNode(edge.m_Start, before.Edge.m_Start) || !SameNode(edge.m_End, before.Edge.m_End)) return false;
                        Bezier4x3 after = EntityManager.GetComponentData<Curve>(entity).m_Bezier;
                        const float epsilon = 0.001f;
                        if (math.distance(after.a, before.Curve.a) > epsilon || math.distance(after.b, before.Curve.b) > epsilon
                            || math.distance(after.c, before.Curve.c) > epsilon || math.distance(after.d, before.Curve.d) > epsilon) return false;
                    }
                return true;
            }
            finally { _forcedNeighbours.Clear(); }

            bool SameNode(Entity preview, Entity original) => preview == original
                || EntityManager.HasComponent<Temp>(preview) && EntityManager.GetComponentData<Temp>(preview).m_Original == original;
        }

        private void RejectForcedPreview(string reason)
        {
            foreach (RoadSubmission s in _batch) RefuseRetry(s, _forcePreview[s] + "; " + reason);
            _forcedNeighbours.Clear();
            RestoreRetryChecks();
            _batch.Clear();
            Discard();
        }

        // ApplyNetSystem can delete an original on Delete, Replace or Combine, and can write
        // a modified curve to its original entity. Snapshot originals before asking it to apply.
        private void RememberForcedNeighbours()
        {
            using (NativeArray<Entity> edges = _tempEdges.ToEntityArray(Allocator.Temp))
                foreach (Entity preview in edges)
                {
                    Temp temp = EntityManager.GetComponentData<Temp>(preview);
                    Remember(temp.m_Original, temp.m_Flags);
                }
            using (NativeArray<Entity> nodes = _tempNodes.ToEntityArray(Allocator.Temp))
                foreach (Entity preview in nodes)
                {
                    Temp temp = EntityManager.GetComponentData<Temp>(preview);
                    if (temp.m_Original == Entity.Null || (temp.m_Flags & (TempFlags.Delete | TempFlags.Replace)) == 0
                        || !EntityManager.HasBuffer<ConnectedEdge>(temp.m_Original)) continue;
                    foreach (ConnectedEdge arm in EntityManager.GetBuffer<ConnectedEdge>(temp.m_Original, true))
                        Remember(arm.m_Edge, temp.m_Flags);
                }

            void Remember(Entity original, TempFlags flags)
            {
                if (original == Entity.Null || !EntityManager.HasComponent<Edge>(original)
                    || !EntityManager.HasComponent<Curve>(original)) return;
                if (_forcedNeighbours.TryGetValue(original, out var before))
                    _forcedNeighbours[original] = (before.Edge, before.Prefab, before.Curve, before.Flags | flags);
                else
                    _forcedNeighbours.Add(original, (EntityManager.GetComponentData<Edge>(original), PrefabEntity(original),
                        EntityManager.GetComponentData<Curve>(original).m_Bezier, flags));
            }
        }

        private void ReportForcedNeighbourChanges()
        {
            foreach (var pair in _forcedNeighbours)
            {
                Entity neighbour = pair.Key;
                var before = pair.Value;
                bool gone = !EntityManager.HasComponent<Edge>(neighbour) || EntityManager.HasComponent<Deleted>(neighbour);
                string? change = gone ? "was deleted or replaced" : null;
                if (!gone)
                {
                    Edge current = EntityManager.GetComponentData<Edge>(neighbour);
                    if (current.m_Start != before.Edge.m_Start || current.m_End != before.Edge.m_End
                        || PrefabEntity(neighbour) != before.Prefab || !EntityManager.HasComponent<Curve>(neighbour))
                        change = "changed its endpoints or road type";
                    else
                    {
                        Bezier4x3 now = EntityManager.GetComponentData<Curve>(neighbour).m_Bezier;
                        if (math.distance(now.a, before.Curve.a) > EdgeMatchMetres || math.distance(now.b, before.Curve.b) > EdgeMatchMetres
                            || math.distance(now.c, before.Curve.c) > EdgeMatchMetres || math.distance(now.d, before.Curve.d) > EdgeMatchMetres)
                            change = "changed its curve";
                    }
                }
                if (change == null) continue;
                string[] matches = _appliedPasses.Keys.Where(s => Prefab(s.PrefabId) == before.Prefab
                    && KnownNode(s.StartEndpoint) == before.Edge.m_Start && KnownNode(s.EndEndpoint) == before.Edge.m_End)
                    .Select(s => s.PieceId).Distinct().ToArray();
                string courses = string.Join(", ", _forcePreview.Keys.Select(s => s.PieceId));
                string identity = matches.Length > 0 ? " (" + string.Join(", ", matches) + ")" : string.Empty;
                string note = "After forcing " + courses + ", neighbouring edge " + EntityCode(neighbour) + identity
                    + " from (" + F(before.Curve.a.x) + ", " + F(before.Curve.a.z) + ") to (" + F(before.Curve.d.x) + ", " + F(before.Curve.d.z)
                    + ") " + change + " (preview flags " + before.Flags + ").";
                _alternativeRoundNotes.Add(note);
                Import.ImportLog.Write(note);
            }
            _forcedNeighbours.Clear();
        }

        private void CountRetryErrors(IEnumerable<RoadSubmission> pieces, string reasons, string site)
        {
            if (!PreserveRoadTopology || !_retrying || _forcePreview.Count != 0 || _shapeCandidate != null) return;
            foreach (string reason in reasons.Split(new[] { ", " }, StringSplitOptions.None))
            {
                if (!_retryErrorsBySite.TryGetValue(reason, out var counts))
                    _retryErrorsBySite.Add(reason, counts = new HashSet<(RoadSubmission, string)>());
                foreach (RoadSubmission piece in pieces) counts.Add((piece, site));
            }
        }

        private void AddRetryErrorNotes()
        {
            foreach (var reason in _retryErrorsBySite.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                int At(string site) => reason.Value.Count(p => p.Site == site);
                _alternativeRoundNotes.Add($"Strict retry flags for {reason.Key} (unique pieces per location): "
                    + $"{At("own edge")} on own edges, {At("node")} on nodes, {At("neighbour edge")} on neighbouring edges, {At("other")} on other entities.");
            }
        }

        private bool AdvanceUnchanged()
        {
            if (_roadPlan == null || _unchangedDone) return false;
            EndPass();
            if (_unchanged == null)
            {
                _unchanged = new UnchangedRoadRetries(OrderedSetAside(), Import.ImportExperiments.UnchangedAlone, Import.ImportExperiments.UnchangedNear);
                _unchangedPhaseBegan = UnityEngine.Time.realtimeSinceStartup;
            }
            var next = _unchanged.Next(UnchangedElapsed);
            if (next.Count == 0)
            {
                _setAside.Clear();
                _setAside.AddRange(_unchanged.Remaining);
                _setAsideSet.IntersectWith(_setAside);
                _unchanged = null;
                _unchangedDone = true;
                return false;
            }
            RestoreRetryChecks();
            _queue = Batched(next, retryKeys: !_unchanged.PreviewAlone, size: _unchanged.PreviewAlone ? 1 : _batchSize);
            _cursor = 0;
            _unchangedBegan = UnityEngine.Time.realtimeSinceStartup;
            BeginPass((_phase ?? "ground") + " unchanged retry " + _unchanged.Pass);
            return true;
        }

        private float UnchangedElapsed => UnityEngine.Time.realtimeSinceStartup - _unchangedPhaseBegan;

        private void DiscardUnchanged(bool rememberSoloRefusal = false)
        {
            _unchanged!.SplitRefusedBatch(_batch, _halves, rememberSoloRefusal);
            _batch.Clear();
            Discard();
        }

        // Two pieces at opposite ends of an existing arm can both change that arm's preview.
        private IEnumerable<string> RetryBatchKeys(RoadSubmission piece)
        {
            foreach (string key in BatchKeys(piece)) yield return key;
            foreach (string endpoint in SubmissionBatches.Endpoints(piece))
            {
                Entity node = KnownNode(endpoint);
                if (node == Entity.Null || !EntityManager.HasBuffer<ConnectedEdge>(node)) continue;
                yield return "node:" + EntityCode(node);
                foreach (ConnectedEdge arm in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                    yield return "edge:" + EntityCode(arm.m_Edge);
            }
        }

        private void ReadRetryPreview(List<RoadRefusal> errors, bool unexplained)
        {
            bool relaxed = _forcePreview.Count > 0;
            RestoreRetryChecks();
            if (_batch.Count > 1)
            {
                var collisions = PreserveRoadTopology ? errors.Where(r => RoadsRetry.CollisionRefusal(r.Reason)).ToArray() : Array.Empty<RoadRefusal>();
                if (unexplained || _retrySharesError || collisions.Length > 0)
                {
                    _tally.AddSplit();
                    // Going solo changes which neighbour and untyped errors may be forced. Keep
                    // the original subdivision whenever that could matter to any piece in the batch.
                    if (!relaxed && !unexplained && !_retrySharesError && errors.All(r => _ownErrors.Contains(r.Submission)
                        && !r.Reason.Contains(RoadsRetry.UntypedError) && !r.Reason.EndsWith(RoadsRetry.NeighbourSuffix, StringComparison.Ordinal)))
                    {
                        var split = SubmissionBatches.IsolateCollisionRefusals(_batch,
                            new HashSet<RoadSubmission>(collisions.Select(r => r.Submission)), HalfWidth, RetryBatchKeys);
                        if (split.Count > 0)
                        {
                            _halves.InsertRange(0, split);
                            _batch.Clear();
                            Discard();
                            return;
                        }
                    }
                    Bisect();
                    Discard();
                    return;
                }
            }

            if (unexplained)
            {
                RoadSubmission piece = _batch[0];
                // Isolation ties the refusal to this course. The exact relaxed preview still
                // needs to generate the entire course and clear every remaining error.
                BlameUnmapped(piece);
                string adjacent = UnexplainedReason();
                if (errors.Count > 0)
                    adjacent = errors[0].Reason + ", " + adjacent.Substring("the game refused it: ".Length);
                errors.Clear();
                errors.Add(new RoadRefusal(piece, adjacent));
            }
            if (!relaxed && QueueShapeRepairs(errors)) return;

            // A relaxed preview that still fails drops its refused parts. Its survivors need a fresh
            // strict preview because removing a neighbour changes the placement being checked.
            var forceable = new Dictionary<RoadSubmission, string>();
            var shapeFallback = new List<RoadSubmission>();
            foreach (RoadRefusal error in errors)
            {
                if (!relaxed && (!_shapeWholeBeforeSplit.Contains(error.Submission) || unexplained)
                    && ForceReasons(error.Submission, error.Reason, _waterPass).Count > 0)
                    forceable.Add(error.Submission, error.Reason);
                else
                {
                    RefuseRetry(error.Submission, error.Reason, shapeFallback);
                    _batch.Remove(error.Submission);
                }
            }
            if (shapeFallback.Count > 0)
                _halves.InsertRange(0, SubmissionBatches.Plan(shapeFallback, _batchSize, RetryBatchKeys).Select(batch => batch.ToList()));

            if (forceable.Count > 0 && forceable.Count == _batch.Count && _batch.SequenceEqual(_seeded))
            {
                // Same pieces, same order and same built network. Remember only this strict decision.
                foreach (var pair in forceable) _forcePreview.Add(pair.Key, pair.Value);
            }
            else if (forceable.Count > 0 && forceable.Count < _batch.Count)
            {
                _halves.Insert(0, _batch.Where(forceable.ContainsKey).ToList());
                _batch.RemoveAll(forceable.ContainsKey);
            }
            Discard();
        }

        private bool AnchoredRailContinuation(RoadSubmission piece) => _what == "rail"
            && _sharedRoadEnds.Contains(piece.StartEndpoint) && _sharedRoadEnds.Contains(piece.EndEndpoint)
            && KnownNode(piece.StartEndpoint) != Entity.Null && KnownNode(piece.EndEndpoint) != Entity.Null;

        private IReadOnlyList<string> ForceReasons(RoadSubmission piece, string refusal, bool water)
        {
            bool rail = AnchoredRailContinuation(piece);
            return RoadsRetry.ForcingReasons(refusal, _forceShape, _forceClearance, water && _forceWater,
                isolatedContinuation: _batch.Count == 1 && (rail || PreserveRoadTopology && RoadsRetry.ContinuesRoad(piece, _sharedRoadEnds)),
                checkCourse: PreserveRoadTopology || rail);
        }

        private void RefuseRetry(RoadSubmission piece, string reason, List<RoadSubmission>? shapeFallback = null)
        {
            if (_wholeRetryParts.TryGetValue(piece, out RetryPlan fallback))
            {
                _wholeRetryParts.Remove(piece);
                bool shapeWhole = _shapeWholeBeforeSplit.Remove(piece);
                _refusals.AddRange(fallback.NotHandedOver);
                if (shapeWhole && shapeFallback != null) shapeFallback.AddRange(fallback.Parts);
                else _halves.InsertRange(0, fallback.Parts.Select(part => new List<RoadSubmission> { part }));
                FlagRow(piece, (_phase ?? "ground") + (shapeWhole ? " whole shape retry refused" : " whole course retry refused"), reason);
            }
            else if (_forceWater && !_waterPass && ForceReasons(piece, reason, water: true).Contains(RoadsReport.ForcedWaterReason))
                _wet.Add(piece);
            else
            {
                Refuse(piece, reason);
                FlagRow(piece, (_phase ?? "ground") + (_waterPass ? " water pass refused" : " second pass refused"), reason);
            }
        }

        private void RelaxRetryChecks()
        {
            if (_forcePreview.Count == 0) return;
            var reasons = new HashSet<string>(_forcePreview.SelectMany(r => ForceReasons(r.Key, r.Value, _waterPass)));
            if (reasons.Contains(RoadsReport.ForcedShapeReason)) _shapeErrors.SwitchOff();
            if (reasons.Contains(RoadsReport.ForcedClearanceReason)) _clearanceErrors.SwitchOff();
            if (reasons.Contains(RoadsReport.ForcedWaterReason)) _waterErrors.SwitchOff();
            if (reasons.Any(r => r.StartsWith("built although the game refused it: ", StringComparison.Ordinal))) _errors.SwitchOff();
        }

        private void RestoreRetryChecks()
        {
            _forcePreview.Clear();
            _waterErrors.Restore();
            _clearanceErrors.Restore();
            _shapeErrors.Restore();
            _errors.Restore();
        }

        private void RecordForcing(RoadSubmission piece, string refusal)
        {
            var reasons = ForceReasons(piece, refusal, _waterPass);
            bool neighbour = refusal.EndsWith(RoadsRetry.NeighbourSuffix, StringComparison.Ordinal);
            int? attempts = null;
            if (reasons.Contains(RoadsReport.ForcedShapeReason))
            {
                _forcedShapes.Forced(piece);
                if (PreserveRoadTopology)
                {
                    _shapeForced++;
                    attempts = ShapeAttempts(piece);
                }
            }
            foreach (string reason in reasons)
                _forced.Add(new RoadForcing(piece, reason, reason == RoadsReport.ForcedShapeReason ? attempts : null, onNeighbour: neighbour));
            _passForced++;
            FlagRow(piece, (_phase ?? "ground") + (_waterPass ? " water pass forced" : " second pass forced"),
                refusal + (attempts.HasValue ? "; forced after " + attempts.Value + " shape repair " + (attempts == 1 ? "try" : "tries") : string.Empty));
        }
    }
}
