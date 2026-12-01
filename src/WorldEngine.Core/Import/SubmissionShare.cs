using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// How far a step that hands pieces to the game has come (roads, paths, tracks), for the time
    /// left. The pieces are handed over phase by phase (ground, bridges, tunnels). Each phase has a
    /// fast first pass, then the pieces the game refused are tried again one by one (unchanged
    /// retries, alternatives, recovery, the second pass). A refused piece costs many times a piece
    /// built at once: in Hong Kong (2026-11-30) the first pass of the ground roads built 17389 pieces
    /// in 37 s and the 935 left over took about 420 s. So the share counts work, not pieces: one unit
    /// a piece of the first pass, <see cref="LeftoverCost"/> units a piece left over.
    /// </summary>
    public static class SubmissionShare
    {
        /// <summary>The share of a phase's pieces expected to be left over, before any has been seen.</summary>
        public const double ExpectedLeftovers = 0.05;

        /// <summary>One phase of a step: its pieces, those handed over in the first pass, those left over, and how far the left over ones are.</summary>
        public readonly struct Phase
        {
            public Phase(int pieces, int handed, double leftovers, double leftoverProgress)
            {
                Pieces = Math.Max(0, pieces); Handed = Math.Max(0, Math.Min(Pieces, handed));
                Leftovers = Math.Max(0d, leftovers); LeftoverProgress = Math.Max(0d, Math.Min(1d, leftoverProgress));
            }

            public int Pieces { get; }
            public int Handed { get; }
            public double Leftovers { get; }
            public double LeftoverProgress { get; }

            /// <summary>A phase handed over in full.</summary>
            public static Phase Done(int pieces, int leftovers) => new Phase(pieces, pieces, leftovers, 1d);

            /// <summary>A phase in its first pass: the pieces left over are those set aside so far, scaled to the whole phase.</summary>
            public static Phase InFirstPass(int pieces, int handed, int setAside)
            {
                double expected = handed > 0 ? Math.Max(setAside, (double)setAside * pieces / handed) : ExpectedLeftovers * pieces;
                return new Phase(pieces, handed, expected, 0d);
            }

            /// <summary>A phase past its first pass, on a pass that tries the left over pieces again.</summary>
            public static Phase AfterFirstPass(int pieces, int leftovers, string pass, double within) =>
                new Phase(pieces, pieces, leftovers, LeftoverProgressOf(pass, within));

            /// <summary>A phase not begun.</summary>
            public static Phase Waiting(int pieces, double leftoverShare) => new Phase(pieces, 0, leftoverShare * pieces, 0d);
        }

        /// <summary>Work units a left over piece costs against one of the first pass: 100 for roads, 25 for paths and tracks.</summary>
        public static double LeftoverCost(string what) => what == "roads" ? 100d : 25d;

        /// <summary>
        /// How far the left over pieces are, by the pass that tries them: the unchanged retries are the
        /// first quarter, the alternatives and the recovery the next fifth, the second pass the half
        /// after that and the water pass the rest. <paramref name="within"/> is how far that pass is.
        /// </summary>
        public static double LeftoverProgressOf(string pass, double within)
        {
            within = double.IsNaN(within) ? 0d : Math.Max(0d, Math.Min(1d, within));
            if (pass == null) return 0d;
            if (pass.Contains("unchanged retry")) return 0.25 * within;
            if (pass.Contains("alternatives")) return 0.25 + 0.05 * within;
            if (pass.Contains("recovery")) return 0.30 + 0.15 * within;
            if (pass.Contains("second pass")) return 0.45 + 0.50 * within;
            if (pass.Contains("water pass")) return 0.95 + 0.05 * within;
            return 0d;
        }

        /// <summary>The share of the step's work done, 0 to 1.</summary>
        public static double Of(IEnumerable<Phase> phases, double leftoverCost)
        {
            if (phases == null) throw new ArgumentNullException(nameof(phases));
            double work = 0d, done = 0d;
            foreach (Phase p in phases)
            {
                work += p.Pieces + leftoverCost * p.Leftovers;
                done += p.Handed + leftoverCost * p.Leftovers * p.LeftoverProgress;
            }
            return work <= 0d ? 0d : Math.Max(0d, Math.Min(1d, done / work));
        }

        /// <summary>The share of pieces left over in the phases begun so far, for the phases still waiting; <see cref="ExpectedLeftovers"/> when none has shown any yet.</summary>
        public static double LeftoverShare(IEnumerable<Phase> begun)
        {
            Phase[] phases = begun.Where(p => p.Handed > 0).ToArray();
            double pieces = phases.Sum(p => (double)p.Pieces);
            return pieces <= 0d ? ExpectedLeftovers : Math.Max(ExpectedLeftovers, phases.Sum(p => p.Leftovers) / pieces);
        }
    }
}
