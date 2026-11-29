using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Game.Tools;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    public sealed partial class RoadSubmissionSystem
    {
        private bool GroundRecoveryActive => _groundRecovery != null;
        private IReadOnlyDictionary<RoadSubmission, RoadServiceStub>? _groundRecovery;
        private readonly HashSet<RoadSubmission> _confirmedService = new HashSet<RoadSubmission>();
        private readonly HashSet<RoadSubmission> _cannotOmitService = new HashSet<RoadSubmission>();
        private const float RecoverySeconds = 90f;
        private const float RecoveryPieceSeconds = 2f;
        private Task<(RoadCensusCandidate[] Candidates, IReadOnlyDictionary<RoadSubmission, RoadServiceStub> Stubs)>? _recoveryCandidates;
        private readonly Dictionary<RoadSubmission, float> _recoveryPieceBegan = new();
        private float _recoveryBegan;
        private bool _recoveryExpired;
        private int _recoveredGround;

        private static float RecoveryNow => UnityEngine.Time.realtimeSinceStartup;
        private bool RecoveryExpired => RecoveryNow - _recoveryBegan >= RecoverySeconds;

        private bool RecoveryPieceExpired(RoadSubmission original) =>
            _recoveryPieceBegan.TryGetValue(original, out float began) && RecoveryNow - began >= RecoveryPieceSeconds;

        private bool StartGroundRecovery()
        {
            if (_raisedPhase || _roadPlan == null || _census == null) return false;
            RoadCensusCandidate[] candidates;
            IReadOnlyDictionary<RoadSubmission, RoadServiceStub> stubs;
            try
            {
                if (_recoveryCandidates == null)
                {
                    RoadsPlan plan = _roadPlan;
                    var placed = _census.Placed.ToArray();
                    var refused = _setAside.Select(s =>
                    {
                        _blameOf.TryGetValue(s, out var blame);
                        var mark = blame.At.HasValue ? new RoadPoint(blame.At.Value.x, blame.At.Value.z) : (RoadPoint?)null;
                        return (Request: new RoadCensusRequest(s, FlaggedClearance(s), mark), Piece: s, Shape: FlaggedShape(s),
                            Overlap: _setAsideReasons.TryGetValue(s, out string? reason) && reason.Contains(Words(nameof(ErrorType.OverlapExisting))));
                    }).ToArray();
                    if (!refused.Any(r => r.Shape || r.Overlap)) return false;
                    _recoveryBegan = RecoveryNow;
                    _recoveryCandidates = Task.Run(() =>
                    {
                        var stubs = plan.ServiceStubsForRecovery();
                        var relevant = refused.Where(r => r.Shape || r.Overlap && stubs.ContainsKey(r.Piece)).ToArray();
                        var shape = new HashSet<RoadSubmission>(relevant.Where(r => r.Shape).Select(r => r.Piece));
                        var planned = plan.GroundRecoveryCandidates(relevant.Select(r => r.Request).ToArray(), placed, stubs)
                            .Where(c => !shape.Contains(c.Original) || c.Parts.All(p => p.PrefabId == c.Original.PrefabId)).ToArray();
                        return (planned, stubs);
                    });
                }
                if (!_recoveryCandidates.IsCompleted) return true;
                (candidates, stubs) = _recoveryCandidates.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not plan ground recovery: " + ex.Message);
                _recoveryCandidates = null;
                return false;
            }
            _recoveryCandidates = null;
            if (candidates.Length == 0) return false;

            _groundRecovery = stubs;
            _confirmedService.Clear();
            _cannotOmitService.Clear();
            _recoveryPieceBegan.Clear();
            _recoveryExpired = false;
            _recoveredGround = 0;
            var queue = new List<RoadSubmission>();
            _breaks.Clear();
            foreach (RoadCensusCandidate candidate in candidates)
            {
                _breaks.Add(queue.Count);
                foreach (RoadSubmission part in candidate.Parts) _census.ByPart.Add(part, candidate);
                queue.AddRange(candidate.Parts);
            }
            RestoreRetryChecks();
            _queue = queue;
            _cursor = 0;
            _census.Active = true;
            BeginPass("ground recovery");
            return true;
        }

        private bool SkipGroundRecovery(RoadSubmission part)
        {
            RoadSubmission original = _census!.ByPart[part].Original;
            if (!_setAsideSet.Contains(original)) return true;
            if (!RecoveryPieceExpired(original)) return false;
            _cannotOmitService.Add(original);
            return true;
        }

        private void StopGroundRecoveryForBudget()
        {
            _recoveryExpired = true;
            // A stub with a pending check cannot be called a confirmed refusal. Stubs already
            // completely checked can still use their original outcome.
            foreach (RoadSubmission part in _batch.Concat(_halves.SelectMany(batch => batch)).Concat(_queue.Skip(_cursor)))
                _cannotOmitService.Add(_census!.ByPart[part].Original);
            _batch.Clear();
            _halves.Clear();
            _cursor = _queue.Count;
        }

        private void ReadGroundRecovery(RoadCensusCandidate candidate, string verdict)
        {
            if (verdict == "accepted")
            {
                var overlaps = new List<RoadRefusal>();
                CheckRoadOverlaps(overlaps);
                if (overlaps.Count == 0)
                {
                    Ask(ToolOutputGuard.Output.Apply);
                    _stage = Stage.Emit;
                    return;
                }
                verdict = overlaps[0].Reason;
            }

            if (_groundRecovery!.ContainsKey(candidate.Original))
            {
                if (!RoadsPlan.CanOmitRefusedServiceStub(verdict))
                    _cannotOmitService.Add(candidate.Original);
                else if (candidate.Kind == "original")
                    _confirmedService.Add(candidate.Original);
            }
            FlagRow(candidate.Original, "ground recovery refused", candidate.Kind + " (" + candidate.Change + "): " + verdict);
            _batch.Clear();
            Discard();
        }

        private void AppliedGroundRecovery()
        {
            Census c = _census!;
            RoadCensusCandidate candidate = c.ByPart[_batch[0]];
            RoadSubmission? neighbour = null;
            if (c.Neighbours.TryGetValue(candidate, out var pair))
            {
                neighbour = pair.Road;
                // Do not edit the same built arm again from its old plan.
                c.Built.Remove(pair.Edge);
            }
            _acceptedAlternatives.AddRange(candidate.AcceptedRecovery(neighbour));
            _setAsideSet.Remove(candidate.Original);
            _setAside.Remove(candidate.Original);
            _recoveredGround++;
            FlagRow(_batch[0], "ground recovery accepted", candidate.Change, candidate.Original);
        }

        private void EndGroundRecovery()
        {
            int omitted = 0;
            foreach (RoadServiceStub stub in _groundRecovery!.Values.Distinct())
                if (stub.AllPiecesRefused(_setAsideSet, _confirmedService, _cannotOmitService) && HasBuiltRoad(stub.Junction))
                {
                    string reason = "the short " + stub.Kind + " only serves a dead end, and the game refused all its previews for a folded or overlapping outline";
                    foreach (RoadSubmission piece in stub.Pieces)
                    {
                        Refuse(piece, reason);
                        _setAsideSet.Remove(piece);
                        _setAside.Remove(piece);
                    }
                    omitted++;
                }
            string note = FormattableString.Invariant($"ground recovery: {_recoveredGround} road pieces built after a strict preview, {omitted} short service dead ends skipped in {RecoveryNow - _recoveryBegan:0.0} s")
                + (_recoveryExpired ? "; time limit reached, remaining originals continue to the second pass" : string.Empty);
            _alternativeRoundNotes.Add(note);
            Import.ImportLog.Write(note);
            _groundRecovery = null;
            _census!.Active = false;
            _census.ByPart.Clear();
            _census.Neighbours.Clear();
            if (!_census.Record) _census = null;

            bool HasBuiltRoad(string junction) => IsLiveRoadNode(KnownNode(junction));
        }
    }
}
