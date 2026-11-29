using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Which submitted piece a game error belongs to (ticket #83). The game's course split
    /// (CourseSplitSystem.AddCourse, 1.6.4f1) gives the k-th part of a split course the seed
    /// m_RandomSeed + k, so consecutive seeds made a split piece's second part name the next piece
    /// of the batch. Seeds are now strided: every part of a piece decodes to that piece.
    /// </summary>
    internal static class ErrorBlameTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += EveryPartOfASplitCourseNamesItsOwnPiece();
            checks += ConsecutiveBatchesNeverShareASeed();
            checks += ASeedOutsideTheBatchNamesNoPiece();
            checks += AnEdgeOffThePiecesCurveIsNotItsOwn();
            checks += TheSummaryCountsHowEachErrorWasMapped();
            Console.WriteLine("Error blame tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int EveryPartOfASplitCourseNamesItsOwnPiece()
        {
            var seeds = new SubmissionSeeds();
            seeds.Begin(128);
            int seed5 = seeds.SeedOf(5);
            // The game adds the part's index to the definition seed and keeps 16 bits.
            Check(seeds.TryPiece((ushort)(seed5 + 0), out int i0, out int p0) && i0 == 5 && p0 == 0, "a course's first part names its piece");
            Check(seeds.TryPiece((ushort)(seed5 + 1), out int i1, out int p1) && i1 == 5 && p1 == 1, "its second part names the same piece, not piece 6");
            Check(seeds.TryPiece((ushort)(seed5 + 7), out int i7, out _) && i7 == 5, "and so does its eighth");
            int last = seeds.SeedOf(127);
            Check(seeds.TryPiece((ushort)(last + 3), out int il, out _) && il == 127, "the last piece's parts name it");
            return 4;
        }

        private static int ConsecutiveBatchesNeverShareASeed()
        {
            var seeds = new SubmissionSeeds();
            var seen = new HashSet<int>();
            bool unique = true;
            for (int batch = 0; batch < 3; batch++)
            {
                seeds.Begin(128);
                for (int i = 0; i < 128; i++) for (int part = 0; part < SubmissionSeeds.Stride; part++) unique &= seen.Add((seeds.SeedOf(i) + part) & 0xFFFF);
            }
            Check(unique, "three full batches in a row use no seed twice, parts included");
            seeds.Begin(10);
            int previous = seeds.SeedOf(0);
            seeds.Begin(10);
            Check(!seeds.TryPiece((ushort)previous, out _, out _), "an error left on the previous preview's edge names no piece of this one");
            return 2;
        }

        private static int ASeedOutsideTheBatchNamesNoPiece()
        {
            var seeds = new SubmissionSeeds();
            seeds.Begin(3);
            Check(!seeds.TryPiece((ushort)seeds.SeedOf(3), out _, out _), "a seed past the batch's last piece names none");
            Check(!seeds.TryPiece((ushort)(seeds.SeedOf(0) - 1), out _, out _), "nor one before its first");
            return 2;
        }

        private static int AnEdgeOffThePiecesCurveIsNotItsOwn()
        {
            RoadSubmission s = Piece(0, 0, 100, 0);
            Check(Math.Abs(ErrorBlame.DistanceToPiece(s, 50, 3) - 3) < 0.01, "distance to the planned curve: 3 m beside its middle");
            Check(Math.Abs(ErrorBlame.DistanceToPiece(s, 130, 40) - 50) < 0.01, "50 m from its end");
            Check(ErrorBlame.OnPiece(s, 70, 0.5), "a split part's middle lies on the piece");
            Check(!ErrorBlame.OnPiece(s, 70, 30), "an existing road's split half 30 m away whose random seed falls in the batch is not the piece's own");
            return 4;
        }

        private static int TheSummaryCountsHowEachErrorWasMapped()
        {
            var tally = new BlameTally();
            tally.Add(BlameHow.OwnEdge, 1.0);
            tally.Add(BlameHow.Junction, 3.0);
            tally.Add(BlameHow.DisturbedEdge, null);
            tally.Add(BlameHow.Position, 9.0);
            tally.Add(BlameHow.Unmapped, null);
            tally.Add(BlameHow.Connected, null);
            tally.Add(BlameHow.PreExisting, 40.0);
            tally.AddSplit();
            Check(tally.Direct == 4 && tally.Fallback == 1 && tally.Unmapped == 1 && tally.PreExisting == 1, "own edge, junction, disturbed and connected edges are direct; position is a fallback; a built road's own shape is counted apart");
            Check(tally.MedianDistance == 3.0, "median blame distance of the located errors: 3 m (an ignored error has no blame distance)");
            Check(tally.Summary("roads") == "roads error blame: 4 mapped directly (1 own edge, 1 junction, 1 road it disturbed, 1 further along the roads it disturbed), 1 by position, 1 unmapped, 1 ignored as a built road's own invalid shape; 1 batches split in halves for an unmapped error; median blame distance 3.0 m",
                "summary line: " + tally.Summary("roads"));
            Check(BlameTally.Code(BlameHow.Connected) == "direct:connected" && BlameTally.Code(BlameHow.Junction) == "direct:junction" && BlameTally.Code(BlameHow.Position) == "fallback:position", "row codes");
            Check(new BlameTally().Summary("paths").EndsWith("median blame distance n/a", StringComparison.Ordinal), "no located error: no median");
            return 5;
        }

        private static RoadSubmission Piece(double x0, double z0, double x1, double z1) =>
            new RoadSubmission("f", "osm:way:1", "osm:way:1:part:0", "RoadPrefab:Small Road", "a", "b",
                new RoadPoint(x0, z0), new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Error blame: " + message);
        }
    }
}
