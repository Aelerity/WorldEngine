using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #84: in the SF Everything run (2141335f) 3,188 of 17,792 ground path pieces were shorter
    /// than the game's shortest path edge (2 x (half width, at least 2 m, + 0.16 m)); 987 of them were
    /// flagged and then refused in the second pass as too short to force (~960 of the 1,213 path pieces
    /// not built). A short piece at a joint where only one other path of the same type continues is
    /// joined to it before submission.
    /// </summary>
    internal static class ShortPiecesTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += AShortPieceJoinsTheNeighbourAtItsJoint();
            checks += AShortPieceBetweenAJointAndAJunctionJoinsAtTheJoint();
            checks += NoJoinAcrossTypesRoadJoinsOrOpposedOneWays();
            checks += NoJoinWhenTheJoinedCurveLeavesThePath();
            Console.WriteLine("Short pieces tests: PASS (" + checks + " checks)");
            return checks;
        }

        private const string Path = "PathwayPrefab:Pavement Path";

        private static List<RoadSubmission> Join(IEnumerable<RoadSubmission> pieces, Func<string, bool>? fixedEnd = null, Func<RoadSubmission, bool>? oneWay = null) =>
            ShortPieces.Join(pieces.ToList(), s => 4.32, s => 1.5, fixedEnd ?? (_ => false), oneWay ?? (_ => false), out _).Where(s => s != null).Select(s => s!).ToList();

        private static int AShortPieceJoinsTheNeighbourAtItsJoint()
        {
            var a = Piece("a", "j", 0, 0, 10, 0);
            var b = Piece("j", "e", 10, 0, 12, 0);
            List<RoadSubmission> result = Join(new[] { a, b });
            Check(result.Count == 1, "two pieces become one: " + result.Count);
            RoadSubmission r = result[0];
            Check(r.StartEndpoint == "a" && r.EndEndpoint == "e" && r.Start.X == 0 && r.End.X == 12, "it runs from a to e: " + r.StartEndpoint + "-" + r.EndEndpoint + " " + r.End.X);
            Check(r.SourceId == a.SourceId, "and keeps the longer neighbour's identity");
            return 3;
        }

        private static int AShortPieceBetweenAJointAndAJunctionJoinsAtTheJoint()
        {
            var a = Piece("a", "j", 0, 0, 10, 0);
            var s = Piece("j", "x", 10, 0, 13, 0);
            var c = Piece("x", "c", 13, 0, 13, 10);
            var d = Piece("x", "d", 13, 0, 13, -10);
            List<RoadSubmission> result = Join(new[] { a, s, c, d });
            Check(result.Count == 3 && result.Any(r => r.StartEndpoint == "a" && r.EndEndpoint == "x"), "the 3 m piece joins a at j and the junction x stays: " + string.Join(" ", result.Select(r => r.StartEndpoint + "-" + r.EndEndpoint)));
            return 1;
        }

        private static int NoJoinAcrossTypesRoadJoinsOrOpposedOneWays()
        {
            var a = Piece("a", "j", 0, 0, 10, 0);
            var b = Piece("j", "e", 10, 0, 12, 0, "PathwayPrefab:TwoWayBikePath");
            Check(Join(new[] { a, b }).Count == 2, "a footpath and a cycle path stay apart");
            var c = Piece("j", "e", 10, 0, 12, 0);
            Check(Join(new[] { a, c }, id => id == "j").Count == 2, "a joint on a road (the path joins it there) is not joined over");
            var back = Piece("e", "j", 12, 0, 10, 0);
            Check(Join(new[] { a, back }, oneWay: _ => true).Count == 2, "one-way paths meeting head to head stay apart");
            Check(Join(new[] { a, back }).Count == 1, "two-way paths drawn in opposite directions join");
            return 4;
        }

        private static int NoJoinWhenTheJoinedCurveLeavesThePath()
        {
            var a = Piece("a", "j", 0, 0, 10, 0);
            var b = Piece("j", "e", 10, 0, 10, 4);
            Check(Join(new[] { a, b }).Count == 2, "a right-angle turn cannot be one curve within 1.5 m of both pieces");
            return 1;
        }

        private static RoadSubmission Piece(string s, string e, double x0, double z0, double x1, double z1, string prefab = Path) =>
            new RoadSubmission("path " + s + e, "osm:way:" + s + e, "osm:way:" + s + e + ":part:0", prefab, s, e,
                new RoadPoint(x0, z0), new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Short pieces: " + message);
        }
    }
}
