using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #86: what the forced path pieces of the SF Everything run (566859c3, 1,972 ground pieces
    /// forced) had in common. Pieces shorter than the game's shortest path between two path junctions
    /// (346) could not be built or forced, and the pieces meeting them were forced at 22% against 13%;
    /// pieces joining a road at 30-60 degrees were forced at 53-62% against about 22% at a right angle.
    /// </summary>
    internal static class PathJoinsTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += AShortPieceBetweenTwoJunctionsMakesThemOne();
            checks += NoCollapseAtRoadJoinsJointsOrTriangles();
            checks += AShallowJoinMeetsTheRoadAtARightAngle();
            checks += RoadDeadEndsJunctionsSteeperAnglesAndShortPiecesAreSquared();
            checks += NoSquaringOfSquareJoinsOrBigBends();
            checks += APieceRepeatingAnotherIsBuiltOnce();
            Console.WriteLine("Path joins tests: PASS (" + checks + " checks)");
            return checks;
        }

        private const string Path = "PathwayPrefab:Pavement Path";

        private static int AShortPieceBetweenTwoJunctionsMakesThemOne()
        {
            // Junction J (three arms) and junction K (three arms) 3 m apart, joined by a 3 m piece.
            var pieces = new List<RoadSubmission>
            {
                Piece("j", "k", 0, 0, 3, 0),
                Piece("a", "j", -20, 0, 0, 0), Piece("b", "j", 0, 20, 0, 0),
                Piece("k", "c", 3, 0, 23, 0), Piece("k", "d", 3, 0, 3, -20),
            };
            RoadSubmission?[] result = PathJoins.CollapseConnectors(pieces, s => 4.32, _ => false, out var collapsed);
            Check(result[0] == null && collapsed.Count == 1, "the 3 m piece goes: " + collapsed.Count);
            var live = result.Where(s => s != null).Select(s => s!).ToList();
            Check(live.All(s => s.StartEndpoint != "k" && s.EndEndpoint != "k"), "every piece at K now meets at J");
            RoadSubmission c = live.Single(s => s.EndEndpoint == "c");
            Check(c.StartEndpoint == "j" && c.Start.X == 0 && c.Start.Z == 0 && c.End.X == 23, "K's arms start at J's position, their far ends stay: " + c.Start + " " + c.End);
            Check(Math.Abs(collapsed[0].Moved - 3) < 1e-9, "moved 3 m");
            return 4;
        }

        private static int NoCollapseAtRoadJoinsJointsOrTriangles()
        {
            var pieces = new List<RoadSubmission>
            {
                Piece("j", "k", 0, 0, 3, 0),
                Piece("a", "j", -20, 0, 0, 0), Piece("b", "j", 0, 20, 0, 0),
                Piece("k", "c", 3, 0, 23, 0), Piece("k", "d", 3, 0, 3, -20),
            };
            PathJoins.CollapseConnectors(pieces, s => 4.32, id => id == "k", out var onRoad);
            Check(onRoad.Count == 0, "K joins a road: stays");
            var joint = new List<RoadSubmission> { Piece("j", "k", 0, 0, 3, 0), Piece("a", "j", -20, 0, 0, 0), Piece("k", "c", 3, 0, 23, 0) };
            PathJoins.CollapseConnectors(joint, s => 4.32, _ => false, out var twoArms);
            Check(twoArms.Count == 0, "two plain joints (ShortPieces joins those): stays");
            var triangle = new List<RoadSubmission>(pieces) { Piece("j", "k", 0, 0, 3, 5) };
            PathJoins.CollapseConnectors(triangle, s => 4.32, _ => false, out var loop);
            Check(loop.Count == 0, "another piece between J and K would shrink to a point: stays");
            PathJoins.CollapseConnectors(pieces, s => 2.0, _ => false, out var longEnough);
            Check(longEnough.Count == 0, "a piece the game can build: stays");
            return 4;
        }

        private static int AShallowJoinMeetsTheRoadAtARightAngle()
        {
            // A 12 m road along x through the join (0,0); a 40 m path arrives there at 45 degrees.
            RoadSubmission[] road = { Road("w", "join", -60, 0, 0, 0), Road("join", "e", 0, 0, 60, 0) };
            var path = Piece("p", "join", -28.28, 28.28, 0, 0);
            RoadSubmission?[] result = PathJoins.SquareRoadJoins(new[] { path }, road, Nets, out var squared);
            RoadSubmission s = result[0]!;
            Check(squared.Count == 1 && Math.Abs(squared[0].Degrees - 45) < 0.5 && squared[0].Road.StartsWith("road "), "one join squared, mapped at 45 degrees: " + string.Join(",", squared.Select(q => q.Degrees + " " + q.Road)));
            Check(s.End.X == 0 && s.End.Z == 0 && s.Start.X == path.Start.X, "both ends stay where they are");
            double dx = s.Control2.X - s.End.X, dz = s.Control2.Z - s.End.Z;
            Check(Math.Abs(dx) < 1e-9 && dz > 0, "the last control point lies straight off the road, on the path's side: " + dx + "," + dz);
            Check(Folds(road, s) <= Folds(road, path), "the shape model expects no more folds than before");
            return 4;
        }

        /// <summary>
        /// Ticket #103: joins the ticket #86 rule left alone were refused far more often than square
        /// ones (road dead ends under 60 degrees 76-78%, 60-75 degrees 26-32%). They are squared where
        /// the shape model expects the fold there to go away.
        /// </summary>
        private static int RoadDeadEndsJunctionsSteeperAnglesAndShortPiecesAreSquared()
        {
            // A path carrying on from a 12 m road's dead end, 11 degrees off straight: it leaves the
            // road's end sideways, on the side it lies.
            RoadSubmission[] deadEnd = { Road("w", "end", -60, 0, 0, 0) };
            var onward = Piece("end", "q", 0, 0, 40, 8);
            RoadSubmission s = PathJoins.SquareRoadJoins(new[] { onward }, deadEnd, Nets, out var a)[0]!;
            Check(a.Count == 1 && Math.Abs(s.Control1.X) < 1e-9 && s.Control1.Z > 0, "a road dead end: squared, leaving sideways on its own side: " + s.Control1);
            Check(Folds(deadEnd, onward) > 0 && Folds(deadEnd, s) < Folds(deadEnd, onward), "the fold the model expects at the dead end goes away: " + Folds(deadEnd, onward) + " -> " + Folds(deadEnd, s));

            // A Y junction (arms east, west and south-west); a path leaves 20 degrees off the east arm,
            // to the north: squared to that arm, it is still clear of the others.
            RoadSubmission[] junction = { Road("j", "e", 0, 0, 60, 0), Road("w", "j", -60, 0, 0, 0), Road("j", "sw", 0, 0, -42, -42) };
            var off = Piece("j", "q", 0, 0, 37.6, 13.7);
            RoadSubmission t = PathJoins.SquareRoadJoins(new[] { off }, junction, Nets, out var b)[0]!;
            Check(b.Count == 1 && Math.Abs(t.Control1.X) < 1e-9 && t.Control1.Z > 0, "a junction: squared to the nearest arm: " + t.Control1);
            Check(Folds(junction, t) <= Folds(junction, off), "no more folds at the junction: " + Folds(junction, off) + " -> " + Folds(junction, t));

            // 68 degrees, and an 8 m piece at 30 degrees, at a road's through node.
            RoadSubmission[] road = { Road("w", "join", -60, 0, 0, 0), Road("join", "e", 0, 0, 60, 0) };
            var steep = Piece("p", "join", -11.2, 27.8, 0, 0);
            PathJoins.SquareRoadJoins(new[] { steep }, road, Nets, out var c);
            Check(c.Count == 1 && Math.Abs(c[0].Degrees - 68) < 0.5, "68 degrees: squared: " + string.Join(",", c.Select(q => q.Degrees)));
            var shortPiece = Piece("p", "join", -6.93, 4, 0, 0);
            RoadSubmission u = PathJoins.SquareRoadJoins(new[] { shortPiece }, road, Nets, out var d)[0]!;
            Check(d.Count == 1 && Math.Abs(u.Control2.X) < 1e-9 && Math.Abs(u.Control2.Z - 4) < 0.01, "an 8 m piece: squared within its last half: " + u.Control2);
            return 6;
        }

        private static int NoSquaringOfSquareJoinsOrBigBends()
        {
            RoadSubmission[] road = { Road("w", "join", -60, 0, 0, 0), Road("join", "e", 0, 0, 60, 0) };
            var square = Piece("p", "join", -5, 30, 0, 0); // about 80 degrees
            PathJoins.SquareRoadJoins(new[] { square }, road, Nets, out var a);
            Check(a.Count == 0, "80 degrees: left as mapped");
            var alongside = Piece("p", "join", -60, 6, 0, 0); // nearly along the road
            PathJoins.SquareRoadJoins(new[] { alongside }, road, Nets, out var c);
            Check(c.Count == 0, "turning a path that runs along the road would move it too far: left as mapped");
            PathJoins.SquareRoadJoins(new[] { Piece("p", "q", -28.28, 28.28, 0, 0) }, road, Nets, out var d);
            Check(d.Count == 0, "no road join: nothing");
            return 3;
        }

        private static readonly GameShape.Net RoadNet = GameShape.Net.Road("R", 12, false), PathNet = GameShape.Net.Path(Path, 3);

        private static GameShape.Net Nets(RoadSubmission s) => s.PrefabId == Path ? PathNet : RoadNet;

        private static int Folds(RoadSubmission[] roads, RoadSubmission path) => GameShape.Predict(roads.Append(path).ToList(), Nets).Count;

        private static RoadSubmission Road(string s, string e, double x0, double z0, double x1, double z1)
        {
            RoadSubmission p = Piece(s, e, x0, z0, x1, z1);
            return new RoadSubmission("road " + s + e, p.SourceId, p.PieceId, "R", s, e, p.Start, p.Control1, p.Control2, p.End);
        }

        private static int APieceRepeatingAnotherIsBuiltOnce()
        {
            var pieces = new List<RoadSubmission>
            {
                Piece("j", "k", 0, 0, 10, 0),
                Piece("k", "j", 10, 0.3, 0, 0.3), // the same course the other way round
                Piece("j", "k", 0, 0, 10, 0).With(c1: new RoadPoint(3, 6), c2: new RoadPoint(7, 6)), // a loop between the same two junctions
                Piece("j", "m", 0, 0, 10, 0),
            };
            bool[] doubles = PathJoins.Doubles(pieces);
            Check(!doubles[0] && doubles[1], "the repeat is dropped, the first kept");
            Check(!doubles[2] && !doubles[3], "another course between the same junctions, or another junction: kept");
            return 2;
        }

        private static RoadSubmission With(this RoadSubmission s, RoadPoint c1, RoadPoint c2) =>
            new RoadSubmission(s.Feature, s.SourceId, s.PieceId, s.PrefabId, s.StartEndpoint, s.EndEndpoint, s.Start, c1, c2, s.End, s.Name);

        private static RoadSubmission Piece(string s, string e, double x0, double z0, double x1, double z1) =>
            new RoadSubmission("path " + s + e, "osm:way:" + s + e, "osm:way:" + s + e + ":part:0", Path, s, e,
                new RoadPoint(x0, z0), new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Path joins: " + message);
        }
    }
}
