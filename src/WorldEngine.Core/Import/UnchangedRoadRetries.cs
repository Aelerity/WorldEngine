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

        private readonly bool _alone;

        /// <param name="alone">Preview every piece on its own from the first round (see <see cref="PreviewAlone"/>).</param>
        private readonly bool _near;
        private readonly HashSet<string> _builtEnds = new HashSet<string>(StringComparer.Ordinal);

        /// <param name="near">
        /// After the first round, retry only the pieces that meet a piece the round before built. A piece far from
        /// every new road is previewed against the same roads as before: San Francisco 2026-11-30, the second and
        /// third rounds previewed 1,160 pieces again in 86 s and built 2. Behind a switch until compared.
        /// </param>
        public UnchangedRoadRetries(IEnumerable<RoadSubmission> pieces, bool alone = false, bool near = false)
        {
            _alone = alone;
            _near = near;
            _order = pieces.Distinct().ToArray();
            _remaining = new HashSet<RoadSubmission>(_order);
        }

        public int Pass { get; private set; }
        public int Tried => _tried.Count;
        public int Accepted { get; private set; }
        public int Splits { get; private set; }
        // Every first-round refusal is isolated. Later rounds can go straight to single pieces.
        // So can the first round: most pieces are refused again (San Francisco 2026-11-30: 31 of 692
        // accepted), and halving a batch down to each refused piece took 1369 previews where one
        // preview a piece takes 692. Behind a switch until a run with it has been compared.
        public bool PreviewAlone => Pass > 1 || _alone;
        public IEnumerable<RoadSubmission> Remaining => _order.Where(_remaining.Contains);

        public bool BudgetExpired(double elapsedSeconds) => elapsedSeconds >= BudgetSeconds;

        public IReadOnlyList<RoadSubmission> Next(double elapsedSeconds)
        {
            if (BudgetExpired(elapsedSeconds) || Pass == PassLimit || (Pass > 0 && Accepted == 0)
                || !_remaining.Any(NeedsSoloPreview))
                return Array.Empty<RoadSubmission>();
            RoadSubmission[] next = _near && Pass > 0
                ? Remaining.Where(p => _builtEnds.Contains(p.StartEndpoint) || _builtEnds.Contains(p.EndEndpoint)).ToArray()
                : Remaining.ToArray();
            if (next.Length == 0) return next;
            Pass++;
            _tried.Clear();
            _builtEnds.Clear();
            Accepted = 0;
            Splits = 0;
            return next;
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
                _builtEnds.Add(piece.StartEndpoint);
                _builtEnds.Add(piece.EndEndpoint);
                _soloRefusalsSinceApply.Clear();
            }
        }
    }
}
