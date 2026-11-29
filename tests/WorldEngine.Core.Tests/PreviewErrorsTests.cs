using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #84: errors the #83 rules could not pin (1,502 roads, 5,497 paths, 412 rail in the SF
    /// Everything run of 2141335f) and so cost a split-in-halves search. A preview holds more than the
    /// batch's own edges: the game copies the built edges at every node a course touches, the built
    /// neighbours of a road a path splits, nodes within its local-connect reach, and the side nets
    /// (AuxiliaryNet) of a course (GenerateNodesSystem.AddConnectedNodes, AddNodesForLocalConnect,
    /// CourseSplitSystem.AddCourse, 1.6.4f1). Each of those errors belongs to the batch piece whose
    /// course brought it into the preview.
    /// </summary>
    internal static class PreviewErrorsTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += AnErrorOnThePiecesOwnEdgeNamesIt();
            checks += ABuiltRoadTwoStepsAwayNamesThePieceThatSplitItsNeighbour();
            checks += AWalkStopsAtTheNearestPieces();
            checks += ASideNetBelongsToTheCourseItRunsBeside();
            checks += ACoursePartOffItsCurveStillNamesItsPieceWithinReach();
            checks += AnUnlinkedErrorGoesToTheNearestPieceWithinReach();
            checks += AMarkAloneNamesThePieceWithinItsOwnWidth();
            checks += NothingNearMeansSplitInHalves();
            checks += AnInvalidShapeOnAnUnchangedBuiltRoadIsNotTheBatchs();
            checks += AnInvalidShapeAtAForcedPartsMarkIsNotTheBatchs();
            checks += OnlyForcedPiecesLeaveMarks();
            Console.WriteLine("Preview errors tests: PASS (" + checks + " checks)");
            return checks;
        }

        // A path P (piece 0) joins built road A-B between its ends: the game splits A-B at S into two
        // halves with random seeds and copies the built road A-X beyond A (both nodes copied).
        private static PreviewErrors Split()
        {
            var pieces = new[] { Piece(50, 0, 50, 30, "PathwayPrefab:Pavement Path") };
            var p = new PreviewErrors(pieces, s => 1.5);
            p.AddNode(1, 0, 0); p.AddNode(2, 100, 0); p.AddNode(3, 50, 0); p.AddNode(4, 50, 30); p.AddNode(5, -80, 0);
            p.AddEdge(new PreviewEdge(10, 3, 4, P(50, 0), P(50, 15), P(50, 30)) { SeedPiece = 0 });   // the path's own edge
            p.AddEdge(new PreviewEdge(11, 1, 3, P(0, 0), P(25, 0), P(50, 0)));                      // split half A-S
            p.AddEdge(new PreviewEdge(12, 3, 2, P(50, 0), P(75, 0), P(100, 0)));                    // split half S-B
            p.AddEdge(new PreviewEdge(13, 5, 1, P(-80, 0), P(-40, 0), P(0, 0)) { Copy = true });    // built road X-A, copied
            return p;
        }

        private static int AnErrorOnThePiecesOwnEdgeNamesIt()
        {
            BlameResult r = Split().OnEdge(10, null);
            Check(r.How == BlameHow.OwnEdge && r.Own && r.Pieces.SequenceEqual(new[] { 0 }), "own edge: " + r);
            BlameResult half = Split().OnEdge(11, null);
            Check(half.How == BlameHow.DisturbedEdge && !half.Own && half.Pieces.SequenceEqual(new[] { 0 }), "the split half meets the path at S: " + half);
            return 2;
        }

        private static int ABuiltRoadTwoStepsAwayNamesThePieceThatSplitItsNeighbour()
        {
            BlameResult r = Split().OnEdge(13, null);
            Check(r.How == BlameHow.Connected && r.Pieces.SequenceEqual(new[] { 0 }), "built road beyond the split road: " + r);
            BlameResult n = Split().OnNode(1, null);
            Check(n.How == BlameHow.Connected && n.Pieces.SequenceEqual(new[] { 0 }), "the split road's far node: " + n);
            return 2;
        }

        private static int AWalkStopsAtTheNearestPieces()
        {
            // Chain: piece 0's edge - n1 - copy c1 - n2 - copy c2 - n3 - piece 1's edge. An error on c1 is piece 0's.
            var pieces = new[] { Piece(0, 0, 10, 0), Piece(40, 0, 50, 0) };
            var p = new PreviewErrors(pieces, s => 4);
            p.AddNode(1, 10, 0); p.AddNode(2, 20, 0); p.AddNode(3, 40, 0); p.AddNode(9, 0, 0); p.AddNode(8, 50, 0);
            p.AddEdge(new PreviewEdge(20, 9, 1, P(0, 0), P(5, 0), P(10, 0)) { SeedPiece = 0 });
            p.AddEdge(new PreviewEdge(21, 1, 2, P(10, 0), P(15, 0), P(20, 0)) { Copy = true });
            p.AddEdge(new PreviewEdge(22, 2, 3, P(20, 0), P(30, 0), P(40, 0)) { Copy = true });
            p.AddEdge(new PreviewEdge(23, 3, 8, P(40, 0), P(45, 0), P(50, 0)) { SeedPiece = 1 });
            BlameResult r = p.OnEdge(21, null);
            Check(r.How == BlameHow.DisturbedEdge && r.Pieces.SequenceEqual(new[] { 0 }), "c1 meets piece 0: " + r);
            BlameResult far = p.OnNode(2, null);
            Check(far.How == BlameHow.Connected && far.Pieces.OrderBy(i => i).SequenceEqual(new[] { 0, 1 }), "node between both copies: both pieces one copy away: " + far);
            return 2;
        }

        private static int ASideNetBelongsToTheCourseItRunsBeside()
        {
            // A side net 10 m beside piece 0, with its own nodes; it carries the piece's seed + k and is owned by its main edge.
            var pieces = new[] { Piece(0, 0, 100, 0) };
            var p = new PreviewErrors(pieces, s => 5);
            p.AddNode(1, 0, 0); p.AddNode(2, 100, 0); p.AddNode(3, 0, 10); p.AddNode(4, 100, 10);
            p.AddEdge(new PreviewEdge(30, 1, 2, P(0, 0), P(50, 0), P(100, 0)) { SeedPiece = 0 });
            p.AddEdge(new PreviewEdge(31, 3, 4, P(0, 10), P(50, 10), P(100, 10)) { SeedPiece = 0, OwnerEdge = 30 });
            BlameResult r = p.OnEdge(31, null);
            Check(r.How == BlameHow.OwnEdge && r.Own && r.Pieces.SequenceEqual(new[] { 0 }), "side net owned by the piece's edge: " + r);
            // Owner not resolved yet: the owner definition gives the main course's ends.
            var q = new PreviewErrors(pieces, s => 5);
            q.AddNode(3, 0, 10); q.AddNode(4, 100, 10);
            q.AddEdge(new PreviewEdge(31, 3, 4, P(0, 10), P(50, 10), P(100, 10)) { OwnerStart = P(0, 0), OwnerEnd = P(100, 0) });
            BlameResult d = q.OnEdge(31, null);
            Check(d.How == BlameHow.OwnEdge && d.Pieces.SequenceEqual(new[] { 0 }), "side net by its owner definition: " + d);
            return 2;
        }

        private static int ACoursePartOffItsCurveStillNamesItsPieceWithinReach()
        {
            var pieces = new[] { Piece(0, 0, 100, 0) };
            var p = new PreviewErrors(pieces, s => 5);
            p.AddNode(3, 0, 9); p.AddNode(4, 100, 9);
            p.AddEdge(new PreviewEdge(40, 3, 4, P(0, 9), P(50, 9), P(100, 9)) { SeedPiece = 0 });
            BlameResult r = p.OnEdge(40, null);
            Check(r.How == BlameHow.OwnEdge && r.Pieces.SequenceEqual(new[] { 0 }), "its seed, 9 m off its curve: " + r);
            var far = new PreviewErrors(pieces, s => 5);
            far.AddNode(3, 0, 300); far.AddNode(4, 100, 300);
            far.AddEdge(new PreviewEdge(41, 3, 4, P(0, 300), P(50, 300), P(100, 300)) { SeedPiece = 0 });
            Check(far.OnEdge(41, null).How == BlameHow.Unmapped, "a built road's split half 300 m away whose random seed falls in the batch names nothing");
            return 2;
        }

        private static int AnUnlinkedErrorGoesToTheNearestPieceWithinReach()
        {
            // A built path node 7 m beside piece 1 is pulled into the preview (local connect) with its edge.
            var pieces = new[] { Piece(0, 0, 100, 0), Piece(0, 40, 100, 40) };
            var p = new PreviewErrors(pieces, s => 5);
            p.AddNode(5, 30, 47); p.AddNode(6, 30, 80);
            p.AddEdge(new PreviewEdge(50, 5, 6, P(30, 47), P(30, 63), P(30, 80)) { Copy = true });
            BlameResult r = p.OnEdge(50, P(30, 60));
            Check(r.How == BlameHow.Position && r.Pieces.SequenceEqual(new[] { 1 }), "nearest piece within half width + reach: " + r);
            BlameResult n = p.OnNode(5, null);
            Check(n.How == BlameHow.Position && n.Pieces.SequenceEqual(new[] { 1 }), "the node itself: " + n);
            return 2;
        }

        private static int AMarkAloneNamesThePieceWithinItsOwnWidth()
        {
            var pieces = new[] { Piece(0, 0, 100, 0), Piece(0, 40, 100, 40) };
            var p = new PreviewErrors(pieces, s => 5);
            BlameResult r = p.AtMark(P(60, 37));
            Check(r.How == BlameHow.Position && r.Pieces.SequenceEqual(new[] { 1 }), "a mark 3 m from piece 1: " + r);
            Check(p.AtMark(P(60, 20)).How == BlameHow.Unmapped, "a mark 20 m from both names neither");
            return 2;
        }

        private static int NothingNearMeansSplitInHalves()
        {
            var pieces = new[] { Piece(0, 0, 100, 0) };
            var p = new PreviewErrors(pieces, s => 5);
            p.AddNode(5, 500, 500); p.AddNode(6, 600, 500);
            p.AddEdge(new PreviewEdge(60, 5, 6, P(500, 500), P(550, 500), P(600, 500)) { Copy = true });
            Check(p.OnEdge(60, null).How == BlameHow.Unmapped, "a copied road 500 m away, linked to nothing");
            Check(p.OnEdge(999, P(50, 0)).How == BlameHow.Position, "an edge missing from the snapshot falls back to its mark");
            return 2;
        }

        // Ticket #86: every unmapped path error logged in the SF and Monaco runs of 566859c3 was an
        // invalid shape on a copy of a built road (Temp flags none) that the game had pulled into the
        // preview through the path's local-connect search, its mark on a road or path forced earlier
        // with the shape check off, and it stayed when the batch was split down to one piece. Such a
        // copy keeps its curve and its nodes keep their edges, so its shape is the built road's own.
        private static int AnInvalidShapeOnAnUnchangedBuiltRoadIsNotTheBatchs()
        {
            var pieces = new[] { Piece(0, 0, 0, 30, "PathwayPrefab:Pavement Path") };
            PreviewErrors Near(bool changed, bool newEdgeAtNode)
            {
                var p = new PreviewErrors(pieces, s => 1.5);
                p.AddNode(1, 0, 0); p.AddNode(2, 0, 30); p.AddNode(7, -60, 40); p.AddNode(8, 60, 40); p.AddNode(9, 60, 90);
                p.AddEdge(new PreviewEdge(10, 1, 2, P(0, 0), P(0, 15), P(0, 30)) { SeedPiece = 0 });
                p.AddEdge(new PreviewEdge(70, 7, 8, P(-60, 40), P(0, 40), P(60, 40)) { Copy = true, Changed = changed });
                p.AddEdge(new PreviewEdge(71, 8, 9, P(60, 40), P(60, 65), P(60, 90)) { Copy = !newEdgeAtNode });
                return p;
            }
            BlameResult r = Near(false, false).OnEdge(70, P(0, 40), invalidShape: true);
            Check(r.How == BlameHow.PreExisting && r.Pieces.Count == 0, "invalid shape on an unchanged built road 10 m from the path: nobody's: " + r);
            Check(Near(false, false).OnEdge(70, P(0, 40)).How == BlameHow.Position, "another error type there still goes to the piece within reach");
            Check(Near(true, false).OnEdge(70, P(0, 40), invalidShape: true).How == BlameHow.Position, "a copy the game combined or modified is changed");
            Check(Near(false, true).OnEdge(70, P(0, 40), invalidShape: true).How == BlameHow.Position, "a new edge at one of its nodes changes its node cut");
            BlameResult linked = Split().OnEdge(13, null, invalidShape: true);
            Check(linked.How == BlameHow.Connected, "a built road next to the road a path split is still pinned through the preview: " + linked);
            return 5;
        }

        // Issue #78, advisor finding 2: 8-12% of path invalid-shape set-asides in the Monaco and SF runs of
        // 237c5985 sat within 3 m of a mark a road piece forced earlier had left. The fold was on the built
        // road already; the path's split changed the copy (split halves have no original), so #86 did not apply.
        private static int AnInvalidShapeAtAForcedPartsMarkIsNotTheBatchs()
        {
            var road = Piece(0, 0, 100, 0);
            var marks = new ForcedShapeMarks();
            marks.Note(road, P(20, 1));
            marks.Forced(road);
            PreviewErrors WithMarks(ForcedShapeMarks? m)
            {
                var pieces = new[] { Piece(50, 0, 50, 30, "PathwayPrefab:Pavement Path") };
                var p = new PreviewErrors(pieces, s => 1.5, m);
                p.AddNode(1, 0, 0); p.AddNode(2, 100, 0); p.AddNode(3, 50, 0); p.AddNode(4, 50, 30); p.AddNode(5, -80, 0);
                p.AddEdge(new PreviewEdge(10, 3, 4, P(50, 0), P(50, 15), P(50, 30)) { SeedPiece = 0 });
                p.AddEdge(new PreviewEdge(11, 1, 3, P(0, 0), P(25, 0), P(50, 0)));
                p.AddEdge(new PreviewEdge(12, 3, 2, P(50, 0), P(75, 0), P(100, 0)) { SeedPiece = 0 });
                p.AddEdge(new PreviewEdge(13, 5, 1, P(-80, 0), P(-40, 0), P(0, 0)) { Copy = true, Changed = true });
                return p;
            }
            BlameResult half = WithMarks(marks).OnEdge(11, P(21, 2.5), invalidShape: true);
            Check(half.How == BlameHow.PreExisting && half.Pieces.Count == 0, "invalid shape on a split half 1.8 m from a forced road's mark: nobody's: " + half);
            BlameResult seeded = WithMarks(marks).OnEdge(12, P(22, 0), invalidShape: true);
            Check(seeded.How == BlameHow.PreExisting, "a split half carrying the path's seed is still not its own edge: " + seeded);
            Check(WithMarks(marks).OnEdge(13, P(19, -1), invalidShape: true).How == BlameHow.PreExisting, "a changed copy beyond it near the mark");
            Check(WithMarks(marks).OnEdge(11, P(25, 0), invalidShape: true).How == BlameHow.DisturbedEdge, "5 m from the mark: still the path's");
            Check(WithMarks(marks).OnEdge(11, P(21, 1)).How == BlameHow.DisturbedEdge, "another error type at the mark: still the path's");
            Check(WithMarks(marks).OnEdge(11, null, invalidShape: true).How == BlameHow.DisturbedEdge, "no mark: still the path's");
            Check(WithMarks(null).OnEdge(11, P(21, 1), invalidShape: true).How == BlameHow.DisturbedEdge, "nothing remembered: still the path's");
            BlameResult own = WithMarks(marks).OnEdge(10, P(50, 1), invalidShape: true);
            var onOwn = new ForcedShapeMarks(); onOwn.Note(road, P(50, 2)); onOwn.Forced(road);
            Check(WithMarks(onOwn).OnEdge(10, P(50, 1), invalidShape: true).How == BlameHow.OwnEdge && own.How == BlameHow.OwnEdge, "a fold on the piece's own edge stays its own, mark or not");
            return 8;
        }

        private static int OnlyForcedPiecesLeaveMarks()
        {
            var forced = Piece(0, 0, 100, 0);
            var refused = Piece(0, 50, 100, 50);
            var marks = new ForcedShapeMarks();
            marks.Note(forced, P(10, 0));
            marks.Note(refused, P(10, 50));
            Check(!marks.Near(P(10, 0)) && marks.Count == 0, "a set-aside piece's mark counts only once it is forced");
            marks.Forced(forced);
            Check(marks.Near(P(12.9, 0)) && !marks.Near(P(13.1, 0)) && !marks.Near(P(10, 50)) && marks.Count == 1, "the forced piece's mark, within 3 m; not the other's");
            marks.Note(forced, P(40, 0));
            marks.Forced(forced);
            Check(marks.Near(P(40, 1)) && marks.Count == 2, "a mark noted after an earlier forcing (another part of the piece) is kept when it is forced again");
            marks.Forget();
            Check(!marks.Near(P(10, 0)) && marks.Count == 0, "forgotten for the next map");
            return 4;
        }

        private static RoadPoint P(double x, double z) => new RoadPoint(x, z);

        private static RoadSubmission Piece(double x0, double z0, double x1, double z1, string prefab = "RoadPrefab:Small Road") =>
            new RoadSubmission("f", "osm:way:1", "osm:way:1:part:0", prefab, "a" + x0 + z0, "b" + x1 + z1,
                new RoadPoint(x0, z0), new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Preview errors: " + message);
        }
    }
}
