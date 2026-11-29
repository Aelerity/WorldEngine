using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>Retry the remaining pieces after a pass that built anything, within a shared phase budget.</summary>
    public sealed class UnchangedRoadRetries
    {
        public const int BudgetSeconds = 120;
        private const int PassLimit = 4;
        private readonly RoadSubmission[] _order;
        private readonly HashSet<RoadSubmission> _remaining;
        private readonly HashSet<RoadSubmission> _tried = new HashSet<RoadSubmission>();
        private readonly HashSet<RoadSubmission> _soloRefusalsSinceApply = new HashSet<RoadSubmission>();

        public UnchangedRoadRetries(IEnumerable<RoadSubmission> pieces)
        {
            _order = pieces.Distinct().ToArray();
            _remaining = new HashSet<RoadSubmission>(_order);
        }

        public int Pass { get; private set; }
        public int Tried => _tried.Count;
        public int Accepted { get; private set; }
        public int Splits { get; private set; }
        // Every first-round refusal is isolated. Later rounds can go straight to single pieces.
        public bool PreviewAlone => Pass > 1;
        public IEnumerable<RoadSubmission> Remaining => _order.Where(_remaining.Contains);

        public bool BudgetExpired(double elapsedSeconds) => elapsedSeconds >= BudgetSeconds;

        public IReadOnlyList<RoadSubmission> Next(double elapsedSeconds)
        {
            if (BudgetExpired(elapsedSeconds) || Pass == PassLimit || (Pass > 0 && Accepted == 0)
                || !_remaining.Any(NeedsSoloPreview))
                return Array.Empty<RoadSubmission>();
            Pass++;
            _tried.Clear();
            Accepted = 0;
            Splits = 0;
            return Remaining.ToArray();
        }

        /// <summary>Split any refused preview, including one with a directly attributed error.</summary>
        public void SplitRefusedBatch(List<RoadSubmission> batch, List<List<RoadSubmission>> pending, bool rememberSoloRefusal = false)
        {
            if (batch.Count < 2)
            {
                if (batch.Count == 1 && rememberSoloRefusal) _soloRefusalsSinceApply.Add(batch[0]);
                return;
            }
            Bisect(batch, pending);
            Splits++;
        }

        // Work through the first half before its sibling or any later batch.
        public static void Bisect(List<RoadSubmission> batch, List<List<RoadSubmission>> pending)
        {
            int half = batch.Count / 2;
            pending.Insert(0, batch.GetRange(half, batch.Count - half));
            pending.Insert(0, batch.GetRange(0, half));
        }

        public void MarkTried(RoadSubmission piece) => _tried.Add(piece);

        // A settled apply invalidates the refusals even when the built piece is far away.
        public bool NeedsSoloPreview(RoadSubmission piece) => !_soloRefusalsSinceApply.Contains(piece);

        public void MarkBuilt(RoadSubmission piece)
        {
            if (_tried.Contains(piece) && _remaining.Remove(piece))
            {
                Accepted++;
                _soloRefusalsSinceApply.Clear();
            }
        }
    }
}
