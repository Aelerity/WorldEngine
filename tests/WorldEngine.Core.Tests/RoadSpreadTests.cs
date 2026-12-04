using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// <see cref="RoadSpread"/>: roads lying on each other with no junction between are parted (the two
    /// carriageways of a motorway mapped closer together than the game's highway is wide), and a dead
    /// end that stops just short of another road's end is joined to it.
    /// </summary>
    internal static class RoadSpreadTests
    {
        private static readonly RoadCatalogue Catalogue = new RoadCatalogue("test", new[]
        {
            new RoadType("wide", 20, 4, 0, true, true, true, false, null, null, null, null, 0),
            new RoadType("street", 10, 1, 1, false, false, true, false, null, null, null, null, 0),
        });

        public static int Run()
        {
            int checks = 0;
            checks += CarriagewaysOnEachOtherArePartedTogetherWithTheirNeighbours();
            checks += RoadsAtDifferentHeightsAndFarApartStay();
            checks += AnEndOnTheMapsEdgeStays();
            checks += ARoadThatCrossesAnotherMayMoveWhileItKeepsItsHeightAboveIt();
            checks += ADeadEndJustShortOfAnotherEndIsJoined();
            checks += ADeadEndFarFromAnyEndStays();
            Console.WriteLine("Road spread tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int CarriagewaysOnEachOtherArePartedTogetherWithTheirNeighbours()
        {
            // Two 20 m carriageways 12 m apart, each of three pieces in a line; a side street joins the middle of one.
            RoadSubmission[] north = Line("n", "wide", 0, 6, 3), south = Line("s", "wide", 0, -6, 3);
            RoadSubmission side = S("side", "street", "n:1", "side:end", 100, 6, 100, 106);
            var plan = new RoadsPlan(north.Concat(south).Append(side));
            RoadSpread.Result result = RoadSpread.Apply(plan, Catalogue);
            Check(result.LyingBefore > 0, "the carriageways are found lying on each other: " + result.LyingBefore);
            double gap = north[1].Start.Z - south[1].Start.Z;
            Check(gap >= 19.5, "the middle pieces are parted to the two half widths: " + gap);
            Check(Moved(north[1], 6) <= RoadSpread.CapMetres + 1e-9 && Moved(south[1], -6) <= RoadSpread.CapMetres + 1e-9, "no end moved further than the cap");
            Check(north[0].End.X == north[1].Start.X && north[0].End.Z == north[1].Start.Z, "pieces of one road still meet at one position");
            Check(side.Start.X == north[1].Start.X && side.Start.Z == north[1].Start.Z, "the side street moved with the junction it joins");
            Check(north[1].Control1.Z == north[1].Start.Z, "a handle moves with its end (the piece stays straight)");
            Check(result.Note().Contains("moved aside"), "the report says roads were moved: " + result.Note());
            // On ground that is not level the roads are parted just the same (the height between two roads side by side is only the ground's slope).
            RoadSubmission[] up = Line("un", "wide", 0, 6, 3), down = Line("us", "wide", 0, -6, 3);
            RoadSpread.Result sloping = RoadSpread.Apply(new RoadsPlan(up.Concat(down)), Catalogue, (x, z) => 100 + z * 0.05 + x * 0.02);
            Check(sloping.EndsMoved > 0 && !sloping.GaveUp && up[1].Start.Z - down[1].Start.Z >= 19.5, "roads on a slope are parted too: " + (up[1].Start.Z - down[1].Start.Z));
            return 8;
        }

        private static int RoadsAtDifferentHeightsAndFarApartStay()
        {
            RoadSubmission[] ground = Line("g", "wide", 0, 0, 3), bridge = Line("b", "wide", 0, 4, 3), far = Line("f", "wide", 0, 60, 3);
            foreach (RoadSubmission s in bridge) { s.Level = 1; s.StartElevationMetres = 9; s.EndElevationMetres = 9; }
            RoadSpread.Result result = RoadSpread.Apply(new RoadsPlan(ground.Concat(bridge).Concat(far)), Catalogue);
            Check(result.LyingBefore == 0 && result.EndsMoved == 0, "a bridge 9 m above a road and a road 60 m away are left alone: " + result.LyingBefore);
            Check(ground[1].Start.Z == 0 && bridge[1].Start.Z == 4 && far[1].Start.Z == 60, "nothing moved");
            Check(result.Note().Length == 0, "nothing to report");
            return 3;
        }

        private static int AnEndOnTheMapsEdgeStays()
        {
            RoadSubmission a = S("a", "wide", "map-edge:1:0", "a:1", 0, 6, 100, 6), b = S("b", "wide", "map-edge:1:1", "b:1", 0, -6, 100, -6);
            RoadSpread.Apply(new RoadsPlan(new[] { a, b }), Catalogue);
            Check(a.Start.Z == 6 && b.Start.Z == -6, "the ends on the map's edge stay where they are");
            Check(a.End.Z > 6 && b.End.Z < -6, "the other ends are parted");
            return 2;
        }

        private static int ARoadThatCrossesAnotherMayMoveWhileItKeepsItsHeightAboveIt()
        {
            // Two level decks 9 m up, 12 m apart, both passing over a street: moved apart they are as high above it as before.
            RoadSubmission a = S("a", "wide", "a:0", "a:1", 0, 6, 100, 6), b = S("b", "wide", "b:0", "b:1", 0, -6, 100, -6);
            RoadSubmission under = S("under", "street", "u:0", "u:1", 50, -80, 50, 80);
            foreach (RoadSubmission deck in new[] { a, b })
            {
                deck.Level = 1; deck.StartElevationMetres = 9; deck.EndElevationMetres = 9; deck.StartHeightMetres = 9; deck.EndHeightMetres = 9;
                deck.Crossings = new[] { new RoadCrossing("under", "road under", 50, deck.Start.Z, 9, 0) };
            }
            RoadSpread.Result level = RoadSpread.Apply(new RoadsPlan(new[] { a, b, under }), Catalogue);
            Check(level.EndsMoved > 0 && a.Start.Z > 6 && b.Start.Z < -6, "decks that stay as high above the street are parted: " + a.Start.Z + " / " + b.Start.Z);

            // The same, but the street climbs across the decks' line (0 m at the south end, 8 m at the north): a deck moved
            // north would stand lower above it, so that deck stays and the other makes the room.
            RoadSubmission c = S("c", "wide", "c:0", "c:1", 0, 6, 100, 6), d = S("d", "wide", "d:0", "d:1", 0, -6, 100, -6);
            RoadSubmission ramp = S("ramp", "street", "r:0", "r:1", 50, -80, 50, 80);
            ramp.Level = 1; ramp.StartHeightMetres = 0; ramp.EndHeightMetres = 8; ramp.EndElevationMetres = 8;
            foreach (RoadSubmission deck in new[] { c, d })
            {
                deck.Level = 2; deck.StartElevationMetres = 13; deck.EndElevationMetres = 13; deck.StartHeightMetres = 13; deck.EndHeightMetres = 13;
            }
            RoadSpread.Apply(new RoadsPlan(new[] { c, d, ramp }), Catalogue);
            Check(c.Start.Z == 6 && c.End.Z == 6, "a deck that would come closer to the road under it stays: " + c.Start.Z);
            Check(d.Start.Z < -6, "the other deck moves away: " + d.Start.Z);
            return 3;
        }

        private static int ADeadEndJustShortOfAnotherEndIsJoined()
        {
            // Two streets in one line with a 3 m gap between their ends; a third road leaves the far side.
            RoadSubmission left = S("left", "street", "l:0", "l:1", 0, 0, 100, 0), right = S("right", "street", "r:0", "r:1", 103, 0, 200, 0);
            RoadSubmission on = S("on", "street", "r:1", "o:1", 200, 0, 200, 100);
            RoadSpread.Result result = RoadSpread.Apply(new RoadsPlan(new[] { left, right, on }), Catalogue);
            Check(result.DeadEndsJoined == 1, "one dead end is joined: " + result.DeadEndsJoined);
            Check(left.EndEndpoint == right.StartEndpoint, "the two ends are one junction now");
            Check(left.End.X == right.Start.X && left.End.Z == right.Start.Z, "at one position");
            Check(result.Note().Contains("joined"), "and the report says so: " + result.Note());
            return 4;
        }

        private static int ADeadEndFarFromAnyEndStays()
        {
            RoadSubmission left = S("left", "street", "l:0", "l:1", 0, 0, 100, 0), right = S("right", "street", "r:0", "r:1", 130, 0, 200, 0);
            RoadSubmission across = S("across", "street", "c:0", "c:1", 104, -50, 104, -9);
            RoadSpread.Result result = RoadSpread.Apply(new RoadsPlan(new[] { left, right, across }), Catalogue);
            Check(result.DeadEndsJoined == 0, "a dead end 30 m from the next end, and one at a right angle 9.8 m away, stay dead ends: " + result.DeadEndsJoined);
            Check(left.EndEndpoint == "l:1" && left.End.X == 100, "the plan is unchanged");
            return 2;
        }

        private static double Moved(RoadSubmission s, double z) => Math.Abs(s.Start.Z - z);

        private static RoadSubmission[] Line(string id, string prefab, double x, double z, int count) =>
            Enumerable.Range(0, count).Select(i => S(id + i, prefab, id + ":" + i, id + ":" + (i + 1), x + i * 100, z, x + (i + 1) * 100, z)).ToArray();

        private static RoadSubmission S(string id, string prefab, string a, string b, double ax, double az, double bx, double bz) =>
            new RoadSubmission("road " + id, id, id, prefab, a, b, new RoadPoint(ax, az),
                new RoadPoint(ax + (bx - ax) / 3, az + (bz - az) / 3), new RoadPoint(ax + (bx - ax) * 2 / 3, az + (bz - az) * 2 / 3), new RoadPoint(bx, bz));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException("Road spread: " + what);
        }
    }
}
