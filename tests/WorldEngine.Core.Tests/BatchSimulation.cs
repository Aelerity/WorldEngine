using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// An offline model of the Mod's first and second pass (RoadSubmissionSystem) with a fake game
    /// that flags a given set of pieces (ticket #82). It counts previews, re-submissions and frames
    /// the way the Mod spends them, before and after the change, so the saving can be judged without
    /// the game. Not modelled: errors no piece explains (bisection), paths deferred for a road split
    /// twice in one batch, retry parts (each piece set aside is handed over once in the second pass).
    /// </summary>
    internal static class BatchSimulation
    {
        /// <summary>What a run of the model cost.</summary>
        internal sealed class Result
        {
            public int Batches, Previews, Resubmissions, Submissions, Frames, Built, SetAside, ForcedBuilt;
            /// <summary>Discarded previews by the pieces they set aside: [1], [2], [3], [4], [5] = 5 or more (as the log analysis counts them).</summary>
            public readonly int[] SetAsidePerDiscard = new int[6];

            /// <summary>Seconds at a frame time (the owner's San Francisco run: 45 ms for paths, 28 ms for roads).</summary>
            public double Seconds(double frameMs) => Frames * frameMs / 1000d;

            public override string ToString() => Batches + " batches, " + Previews + " previews (" + Resubmissions + " re-submissions), "
                + Submissions + " pieces previewed, " + Frames + " frames (" + Seconds(45).ToString("0", CultureInfo.InvariantCulture) + " s at 45 ms), "
                + Built + " built in the first pass, " + SetAside + " set aside";
        }

        /// <summary>
        /// The game as the log shows it: of the flagged pieces in a preview that touch each other
        /// (share an end), one is reported per preview; flagged pieces apart from the others are all
        /// reported at once. In the owner's San Francisco run 2,768 of 3,212 discarded path previews set
        /// aside exactly one piece.
        /// </summary>
        public static Func<IReadOnlyList<RoadSubmission>, IReadOnlyList<RoadSubmission>> OnePerTouchingGroup(ISet<RoadSubmission> flagged) => batch =>
        {
            var reported = new List<RoadSubmission>();
            // A flagged piece is reported unless a flagged piece reported before it in this preview, or touching one, shares an end with it.
            var groups = new Dictionary<string, int>(StringComparer.Ordinal);
            var parent = new List<int>();
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            var flaggedHere = batch.Where(flagged.Contains).ToList();
            for (int i = 0; i < flaggedHere.Count; i++)
            {
                parent.Add(i);
                foreach (string end in SubmissionBatches.Endpoints(flaggedHere[i]))
                {
                    if (groups.TryGetValue(end, out int other)) parent[Find(i)] = Find(other);
                    else groups.Add(end, i);
                }
            }
            var seen = new HashSet<int>();
            for (int i = 0; i < flaggedHere.Count; i++)
                if (seen.Add(Find(i))) reported.Add(flaggedHere[i]);
            return reported;
        };

        /// <summary>
        /// A stricter reading of the log: one flagged piece is reported per group of the preview's
        /// pieces joined end to end (flagged or not), so a flag far along a chain waits for the one before it.
        /// </summary>
        public static Func<IReadOnlyList<RoadSubmission>, IReadOnlyList<RoadSubmission>> OnePerJoinedGroup(ISet<RoadSubmission> flagged) => batch =>
        {
            var first = new Dictionary<string, int>(StringComparer.Ordinal);
            var parent = new int[batch.Count];
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            for (int i = 0; i < batch.Count; i++)
            {
                parent[i] = i;
                foreach (string end in SubmissionBatches.Endpoints(batch[i]))
                {
                    if (first.TryGetValue(end, out int other)) parent[Find(i)] = Find(other);
                    else first.Add(end, i);
                }
            }
            var seen = new HashSet<int>();
            var reported = new List<RoadSubmission>();
            for (int i = 0; i < batch.Count; i++)
                if (flagged.Contains(batch[i]) && seen.Add(Find(i))) reported.Add(batch[i]);
            return reported;
        };

        /// <summary>A game that reports every flagged piece of a preview at once.</summary>
        public static Func<IReadOnlyList<RoadSubmission>, IReadOnlyList<RoadSubmission>> AllAtOnce(ISet<RoadSubmission> flagged) =>
            batch => batch.Where(flagged.Contains).ToList();

        /// <summary>A share of the pieces, chosen at random with a fixed seed.</summary>
        public static HashSet<RoadSubmission> Flag(IReadOnlyList<RoadSubmission> pieces, double share, int seed)
        {
            var random = new Random(seed);
            int count = (int)Math.Round(share * pieces.Count);
            return new HashSet<RoadSubmission>(pieces.OrderBy(_ => random.Next()).Take(count));
        }

        /// <summary>The Mod before ticket #82: plan order, 64 a batch, 5 frames a preview (emit, wait, read, apply or clear and settle two).</summary>
        public static Result Before(IReadOnlyList<RoadSubmission> pieces, Func<IReadOnlyList<RoadSubmission>, IReadOnlyList<RoadSubmission>> game)
        {
            var first = Chunks(pieces, 64);
            var result = new Result();
            List<RoadSubmission> setAside = FirstPass(first, game, result, appliedFrames: 5, resubmitFrames: 5);
            SecondPass(Chunks(setAside, 64), result, appliedFrames: 5);
            return result;
        }

        /// <summary>The Mod after ticket #82: batches whose pieces never meet, 128 a batch with the road-cull patch, an
        /// applied or cleared preview in 1 + ToolOutputGuard.SettleFrames frames (emit; read and apply or clear; the next batch
        /// goes out two frames after the apply or clear, ticket #83; before it, 2 and 1).</summary>
        public static Result After(IReadOnlyList<RoadSubmission> pieces, Func<IReadOnlyList<RoadSubmission>, IReadOnlyList<RoadSubmission>> game, bool cullPatchActive,
            Func<RoadSubmission, IEnumerable<string>>? keys = null, ICollection<RoadSubmission>? last = null)
        {
            int size = SubmissionBatches.Size(cullPatchActive);
            var result = new Result();
            List<RoadSubmission> setAside = FirstPass(SubmissionBatches.Plan(pieces, size, keys, last), game, result, appliedFrames: 1 + ToolOutputGuard.SettleFrames, resubmitFrames: 1 + ToolOutputGuard.SettleFrames);
            SecondPass(SubmissionBatches.Plan(setAside, size), result, appliedFrames: 1 + ToolOutputGuard.SettleFrames);
            return result;
        }

        // As RoadSubmissionSystem.WaitPreview's first pass: a preview without flags is applied; else the flagged
        // pieces are set aside and the rest previewed again, until the batch is applied or empty.
        private static List<RoadSubmission> FirstPass(IEnumerable<IReadOnlyList<RoadSubmission>> batches, Func<IReadOnlyList<RoadSubmission>, IReadOnlyList<RoadSubmission>> game,
            Result result, int appliedFrames, int resubmitFrames)
        {
            var setAside = new List<RoadSubmission>();
            foreach (IReadOnlyList<RoadSubmission> planned in batches)
            {
                var batch = planned.ToList();
                result.Batches++;
                bool firstPreview = true;
                while (batch.Count > 0)
                {
                    result.Previews++;
                    if (!firstPreview) result.Resubmissions++;
                    firstPreview = false;
                    result.Submissions += batch.Count;
                    IReadOnlyList<RoadSubmission> flags = game(batch);
                    if (flags.Count == 0)
                    {
                        result.Built += batch.Count;
                        result.Frames += appliedFrames;
                        break;
                    }
                    foreach (RoadSubmission s in flags) { setAside.Add(s); batch.Remove(s); }
                    result.SetAside += flags.Count;
                    result.SetAsidePerDiscard[Math.Min(5, flags.Count)]++;
                    result.Frames += resubmitFrames;
                }
            }
            return setAside;
        }

        // The second pass forces the shape: every batch is applied at its first preview.
        private static void SecondPass(IEnumerable<IReadOnlyList<RoadSubmission>> batches, Result result, int appliedFrames)
        {
            foreach (IReadOnlyList<RoadSubmission> batch in batches)
            {
                result.Batches++;
                result.Previews++;
                result.Submissions += batch.Count;
                result.ForcedBuilt += batch.Count;
                result.Frames += appliedFrames;
            }
        }

        private static List<IReadOnlyList<RoadSubmission>> Chunks(IReadOnlyList<RoadSubmission> pieces, int size)
        {
            var result = new List<IReadOnlyList<RoadSubmission>>();
            for (int i = 0; i < pieces.Count; i += size) result.Add(pieces.Skip(i).Take(size).ToList());
            return result;
        }
    }
}
