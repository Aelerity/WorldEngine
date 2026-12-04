using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// <see cref="DoubledRoads"/>: two ground roads between the same two junctions with their surfaces on
    /// each other are built as one; highways, roads at another height and roads round an island stay two.
    /// </summary>
    internal static class DoubledRoadsTests
    {
        private static readonly RoadCatalogue Catalogue = new RoadCatalogue("test", new[]
        {
            new RoadType("highway", 20, 2, 0, true, true, true, false, null, null, null, null, 0),
            new RoadType("oneway", 10, 1, 0, true, false, true, false, null, null, null, null, 0),
            new RoadType("oneway3", 16, 3, 0, true, false, true, false, null, null, null, null, 0),
            new RoadType("street", 12, 1, 1, false, false, true, false, null, null, null, null, 0),
            new RoadType("avenue", 24, 2, 2, false, false, true, false, null, null, null, null, 0),
            new RoadType("alley", 6, 1, 1, false, false, true, false, null, null, null, null, 0),
        });

        public static int Run()
        {
            int checks = 0;
            checks += OppositeOneWaysOnEachOtherBecomeOneTwoWayRoad();
            checks += AOneWayOnATwoWayRoadIsLeftOut();
            checks += RoadsRoundAnIslandHighwaysAndBridgesStay();
            checks += ATramStreetKeepsItsTracks();
            checks += ARoadRunningPastAJunctionOfTheRoadItLiesOnIsJoinedThere();
            checks += TwoPublicStreetsStayTwoAndAServiceRoadGivesWayToItsStreet();
            checks += TwoRoadsFromOneJunctionThatCrossAreAimedApart();
            checks += AnEndLeftOnARoadIsJoinedWhereTheMapJoinsIt();
            checks += APieceOfAStreetBlockMadeTwoWayIsABlockOfItsOwn();
            checks += APieceOfAnotherStreetStandsForOneLyingOnIt();
            checks += ADeadEndOfTheMapIsDrawnBackOffARoad();
            Console.WriteLine("Doubled roads tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int OppositeOneWaysOnEachOtherBecomeOneTwoWayRoad()
        {
            // Two one-way carriageways 3 m apart between the same two junctions, in opposite directions; the plan
            // builds "street" and "avenue" elsewhere on the ground.
            RoadSubmission east = S("east", "oneway", "a", "b", 0, 1.5, 100, 1.5), west = S("west", "oneway", "b", "a", 100, -1.5, 0, -1.5);
            RoadSubmission other = S("other", "street", "b", "c", 100, 0, 200, 0), wide = S("wide", "avenue", "c", "d", 200, 0, 300, 0);
            // (An alley has the same lanes as a street: the type nearest the carriageways' width is taken.)
            var plan = new RoadsPlan(new[] { east, west, other, wide, S("back", "alley", "d", "e", 300, 0, 400, 0) });
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, "road east", string.Empty, 1), new ReportEntry(Outcome.Built, "road west", string.Empty, 1) };
            DoubledRoads.Result result = DoubledRoads.Apply(plan, Catalogue, report);
            Check(result.Pairs == 1 && result.MadeTwoWay == 1, "one pair is found and made two-way: " + result.Pairs + "/" + result.MadeTwoWay);
            Check(plan.Submissions.Count == 4 && plan.Submissions.Contains(east) && !plan.Submissions.Contains(west), "one of the two is left out of the plan");
            Check(east.PrefabId == "street", "the kept road takes the two-way type with the same lanes each way: " + east.PrefabId);
            Check(report.All(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("between the same two junctions")), "both roads are reported as approximated, with the reason");
            Check(result.Note().StartsWith("Doubled roads: 1 pairs", StringComparison.Ordinal), "the Layer note counts the pair: " + result.Note());

            // Three lanes each way: the type nearest in lanes that the plan uses.
            RoadSubmission e3 = S("e3", "oneway3", "a", "b", 0, 2, 100, 2), w3 = S("w3", "oneway3", "b", "a", 100, -2, 0, -2);
            var plan3 = new RoadsPlan(new[] { e3, w3, S("o", "street", "b", "c", 100, 0, 200, 0), S("v", "avenue", "c", "d", 200, 0, 300, 0) });
            DoubledRoads.Apply(plan3, Catalogue);
            Check(plan3.Submissions.Count == 3 && e3.PrefabId == "avenue", "two three-lane one-ways become the widest two-way type in use: " + e3.PrefabId);

            // No two-way type in the plan: the pair stays as it is.
            RoadSubmission e = S("e", "oneway", "a", "b", 0, 1.5, 100, 1.5), w = S("w", "oneway", "b", "a", 100, -1.5, 0, -1.5);
            var bare = new RoadsPlan(new[] { e, w });
            Check(DoubledRoads.Apply(bare, Catalogue).Pairs == 0 && bare.Submissions.Count == 2, "with no two-way type in use the pair stays");
            return 7;
        }

        private static int AOneWayOnATwoWayRoadIsLeftOut()
        {
            RoadSubmission street = S("street", "street", "a", "b", 0, 0, 100, 0), lane = S("lane", "oneway", "a", "b", 0, 2, 100, 2);
            var plan = new RoadsPlan(new[] { lane, street });
            DoubledRoads.Result result = DoubledRoads.Apply(plan, Catalogue);
            Check(result.Pairs == 1 && result.MadeTwoWay == 0 && plan.Submissions.Single() == street && street.PrefabId == "street", "the two-way road is kept as it is and the one-way one left out");
            // Two two-way roads: the wider is kept.
            RoadSubmission alley = S("alley", "alley", "a", "b", 0, 1, 100, 1), wide = S("wide", "street", "b", "a", 100, 0, 0, 0);
            var both = new RoadsPlan(new[] { alley, wide });
            DoubledRoads.Apply(both, Catalogue);
            Check(both.Submissions.Single() == wide, "of two two-way roads the wider is kept");
            return 2;
        }

        private static int RoadsRoundAnIslandHighwaysAndBridgesStay()
        {
            // Round an island: the same two junctions, 30 m apart in the middle.
            RoadSubmission north = Bowed("north", "oneway", "a", "b", 15), south = Bowed("south", "oneway", "b", "a", -15);
            RoadSubmission street = S("street", "street", "b", "c", 100, 0, 200, 0);
            var island = new RoadsPlan(new[] { north, south, street });
            Check(DoubledRoads.Apply(island, Catalogue).Pairs == 0 && island.Submissions.Count == 3, "two roads round an island stay two");

            RoadSubmission h1 = S("h1", "highway", "a", "b", 0, 3, 100, 3), h2 = S("h2", "highway", "b", "a", 100, -3, 0, -3);
            var highways = new RoadsPlan(new[] { h1, h2, S("s", "street", "b", "c", 100, 0, 200, 0) });
            Check(DoubledRoads.Apply(highways, Catalogue).Pairs == 0, "highway carriageways stay divided");

            RoadSubmission ground = S("ground", "street", "a", "b", 0, 0, 100, 0), bridge = S("bridge", "street", "a", "b", 0, 1, 100, 1);
            bridge.Level = 1;
            var stacked = new RoadsPlan(new[] { ground, bridge });
            Check(DoubledRoads.Apply(stacked, Catalogue).Pairs == 0, "a road above another is not its double");

            bool was = DoubledRoads.Enabled;
            try
            {
                DoubledRoads.Enabled = false;
                var off = new RoadsPlan(new[] { S("x", "street", "a", "b", 0, 0, 100, 0), S("y", "street", "a", "b", 0, 1, 100, 1) });
                Check(DoubledRoads.Apply(off, Catalogue).Pairs == 0 && off.Submissions.Count == 2, "switched off, nothing changes");
            }
            finally { DoubledRoads.Enabled = was; }
            return 4;
        }

        private static int ATramStreetKeepsItsTracks()
        {
            RoadSubmission tram = S("tram", "oneway", "a", "b", 0, 1.5, 100, 1.5), back = S("back", "oneway", "b", "a", 100, -1.5, 0, -1.5);
            tram.TramTracks = RoadTramTracks.Both;
            var plan = new RoadsPlan(new[] { tram, back, S("s", "street", "b", "c", 100, 0, 200, 0) });
            Check(DoubledRoads.Apply(plan, Catalogue).Pairs == 0 && plan.Submissions.Count == 3, "two one-way roads of which one carries tram tracks stay as they are");
            RoadSubmission tracks = S("tracks", "oneway", "a", "b", 0, 2, 100, 2), street = S("street", "street", "a", "b", 0, 0, 100, 0);
            tracks.TramTracks = RoadTramTracks.Both;
            var kept = new RoadsPlan(new[] { tracks, street });
            Check(DoubledRoads.Apply(kept, Catalogue).Pairs == 0 && kept.Submissions.Count == 2, "a road with tracks is not left out for one without");
            RoadSubmission plain = S("plain", "oneway", "a", "b", 0, 2, 100, 2), tracked = S("tracked", "street", "a", "b", 0, 0, 100, 0);
            tracked.TramTracks = RoadTramTracks.Both;
            var beside = new RoadsPlan(new[] { plain, tracked });
            Check(DoubledRoads.Apply(beside, Catalogue).Pairs == 0 && beside.Submissions.Count == 2, "nor is a road left out for one with tracks: a tram street stays as it is");
            return 3;
        }

        private static int ARoadRunningPastAJunctionOfTheRoadItLiesOnIsJoinedThere()
        {
            // One block of a divided street merged, the next not: the two-way street a-c runs past junction b, where a
            // side street meets the one-way carriageway a-b-c lying 3 m beside it.
            RoadSubmission street = S("street", "street", "a", "c", 0, 0, 200, 0);
            RoadSubmission one = S("one", "oneway", "a", "b", 0, 0, 100, 3), two = S("two", "oneway", "b", "c", 100, 3, 200, 0);
            RoadSubmission side = S("side", "alley", "b", "far", 100, 3, 100, 80);
            var plan = new RoadsPlan(new[] { street, one, two, side });
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, "road street", string.Empty, 1), new ReportEntry(Outcome.Built, "road one", string.Empty, 1) };
            DoubledRoads.Result result = DoubledRoads.Apply(plan, Catalogue, report);
            Check(result.JoinedPast == 1 && result.Pairs == 2, "the street is joined at the junction and each half found doubled: " + result.JoinedPast + "/" + result.Pairs);
            RoadSubmission[] kept = plan.Submissions.Where(s => s != side).ToArray();
            Check(kept.Length == 2 && kept.All(s => s.SourceId == "street" && s.PrefabId == "street"), "the two-way street is kept, in two pieces: " + string.Join(", ", kept.Select(s => s.SourceId + " " + s.PrefabId)));
            Check(kept[0].StartEndpoint == "a" && kept[0].EndEndpoint == "b" && kept[1].StartEndpoint == "b" && kept[1].EndEndpoint == "c", "the pieces meet at the side street's junction");
            Check(kept[0].End.X == 100 && kept[0].End.Z == 3 && kept[1].Start.Z == 3, "they take the course of the road the street lay on");
            Check(report[0].Outcome == Outcome.Approximated && report[0].Reason.Contains("ran past the junction"), "the report says the street was joined: " + report[0].Reason);
            Check(result.Note().Contains("1 roads ran past a junction"), "the Layer note counts it: " + result.Note());

            // A road well clear of the two it shares ends with (the third side of a block) stays.
            RoadSubmission diagonal = S("diagonal", "street", "a", "c", 0, 0, 200, 0);
            var block = new RoadsPlan(new[] { diagonal, S("up", "street", "a", "b", 0, 0, 100, 60), S("down", "street", "b", "c", 100, 60, 200, 0) });
            Check(DoubledRoads.Apply(block, Catalogue).JoinedPast == 0 && block.Submissions.Count == 3, "the third side of a block is a road of its own");
            return 7;
        }

        private static int TwoPublicStreetsStayTwoAndAServiceRoadGivesWayToItsStreet()
        {
            Func<RoadSubmission, string?> classOf = s => s.SourceId.StartsWith("service", StringComparison.Ordinal) ? "service" : s.SourceId.StartsWith("link", StringComparison.Ordinal) ? "primary_link" : "residential";
            // Two streets with different names (or none) on each other: every street is kept.
            RoadSubmission first = S("first", "street", "a", "b", 0, 0, 100, 0, "First Street"), second = S("second", "street", "a", "b", 0, 2, 100, 2, "Second Street");
            var streets = new RoadsPlan(new[] { first, second });
            Check(DoubledRoads.Apply(streets, Catalogue, null, null, classOf).Pairs == 0 && streets.Submissions.Count == 2, "two streets with different names stay two");
            RoadSubmission row1 = S("row1", "street", "a", "b", 0, 0, 100, 0, ""), row2 = S("row2", "street", "a", "b", 0, 2, 100, 2, "");
            var rows = new RoadsPlan(new[] { row1, row2 });
            Check(DoubledRoads.Apply(rows, Catalogue, null, null, classOf).Pairs == 0 && rows.Submissions.Count == 2, "two streets without a name stay two");
            // A wide two-way service road on a one-way street: the street is kept as it is.
            RoadSubmission street = S("street", "oneway", "a", "b", 0, 0, 100, 0, "First Street"), service = S("service", "avenue", "a", "b", 0, 2, 100, 2, "");
            var mixed = new RoadsPlan(new[] { service, street });
            DoubledRoads.Result result = DoubledRoads.Apply(mixed, Catalogue, null, null, classOf);
            Check(result.Pairs == 1 && mixed.Submissions.Single() == street && street.PrefabId == "oneway", "a service road gives way to the street it lies on, whatever their types");
            RoadSubmission link = S("link", "oneway", "b", "a", 100, 2, 0, 2, ""), main = S("main", "street", "a", "b", 0, 0, 100, 0, "First Street");
            var linked = new RoadsPlan(new[] { link, main });
            Check(DoubledRoads.Apply(linked, Catalogue, null, null, classOf).Pairs == 1 && linked.Submissions.Single() == main, "so does a link");
            return 4;
        }

        private static int TwoRoadsFromOneJunctionThatCrossAreAimedApart()
        {
            // Two carriageways moved onto one junction at (0,0) keep the directions they had side by side: the one
            // ending to the north leaves heading south of the other, so they cross some 30 m on.
            var north = new RoadSubmission("road north", "north", "north", "oneway", "j", "n", new RoadPoint(0, 0), new RoadPoint(33, -6), new RoadPoint(66, 4), new RoadPoint(100, 4));
            var south = new RoadSubmission("road south", "south", "south", "oneway", "s", "j", new RoadPoint(100, -4), new RoadPoint(66, -4), new RoadPoint(33, 6), new RoadPoint(0, 0));
            RoadSubmission apart = S("apart", "street", "j", "w", 0, 0, -100, 0);
            var plan = new RoadsPlan(new[] { north, south, apart });
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, "road north", string.Empty, 1), new ReportEntry(Outcome.Built, "road south", string.Empty, 1), new ReportEntry(Outcome.Built, "road apart", string.Empty, 1) };
            int uncrossed = DoubledRoads.Uncross(plan, report);
            Check(uncrossed == 1, "the crossing pair is found: " + uncrossed);
            Check(Math.Abs(north.Control1.Z - 4d / 3d) < 1e-9 && Math.Abs(south.Control2.Z + 4d / 3d) < 1e-9, "each is aimed from the junction at its own far end: " + north.Control1.Z + " / " + south.Control2.Z);
            Check(north.Control2.Z == 4 && south.Control1.Z == -4, "the handles at the far ends stay");
            Check(north.Start.X == 0 && north.End.Z == 4 && south.Start.Z == -4, "no end moves");
            Check(report[0].Outcome == Outcome.Approximated && report[1].Outcome == Outcome.Approximated && report[2].Outcome == Outcome.Built, "both roads are reported, the third is not");
            Check(DoubledRoads.Uncross(plan) == 0, "nothing crosses any more");
            return 6;
        }

        private static int AnEndLeftOnARoadIsJoinedWhereTheMapJoinsIt()
        {
            Func<string, string, bool> joined = (node, road) => node == "lost";
            // A side road ending 3 m short of a street's centre line, mid-block: the street is cut there and the end joined.
            RoadSubmission street = S("street", "street", "a", "b", 0, 0, 100, 0), side = S("side", "alley", "far", "lost", 50, 60, 50, 3);
            var plan = new RoadsPlan(new[] { street, side });
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, "road street", string.Empty, 1), new ReportEntry(Outcome.Built, "road side", string.Empty, 1) };
            LostJoins.Result result = LostJoins.Apply(plan, Catalogue, 2000, report, joined);
            Check(result.Cut == 1 && plan.Submissions.Count == 3, "the street is cut in two: " + result.Cut + ", " + plan.Submissions.Count + " pieces");
            RoadSubmission[] halves = plan.Submissions.Where(s => s.SourceId == "street").ToArray();
            Check(halves[0].StartEndpoint == "a" && halves[0].EndEndpoint == "lost" && halves[1].StartEndpoint == "lost" && halves[1].EndEndpoint == "b", "both halves meet at the side road's end");
            Check(Math.Abs(halves[0].End.X - 50) < 0.01 && Math.Abs(halves[0].End.Z) < 0.01 && side.End.X == halves[0].End.X && side.End.Z == halves[0].End.Z, "the end lies on the street's centre line");
            Check(report.All(e => e.Outcome == Outcome.Approximated), "both roads are reported as approximated");
            Check(result.Note().StartsWith("Lost joins: 1 ", StringComparison.Ordinal), "the Layer note counts it: " + result.Note());

            // A true dead end beside the street (nothing joins it on the map) stays.
            RoadSubmission s2 = S("s2", "street", "a", "b", 0, 0, 100, 0), aisle = S("aisle", "alley", "far", "end", 50, 60, 50, 3);
            var real = new RoadsPlan(new[] { s2, aisle });
            Check(LostJoins.Apply(real, Catalogue, 2000, null, joined).Cut == 0 && real.Submissions.Count == 2 && aisle.EndEndpoint == "end", "a dead end of the map stays a dead end");

            // Too near the street's end for a junction of its own: the end goes onto the junction there.
            RoadSubmission s3 = S("s3", "street", "a", "b", 0, 0, 100, 0), near = S("near", "alley", "far", "lost", 6, 60, 6, 3);
            var corner = new RoadsPlan(new[] { s3, near, S("o", "street", "a", "c", 0, 0, -100, 0) });
            LostJoins.Result onto = LostJoins.Apply(corner, Catalogue, 2000, null, joined);
            Check(onto.OnJunction == 1 && near.EndEndpoint == "a" && near.End.X == 0 && near.End.Z == 0 && corner.Submissions.Count == 3, "near the street's end, the junction there takes it");

            // On the map's edge, alongside, or out of reach: left alone.
            RoadSubmission s4 = S("s4", "street", "a", "b", 900, 0, 1000, 0), edge = S("edge", "alley", "far", "lost", 990, 60, 990, 3);
            Check(LostJoins.Apply(new RoadsPlan(new[] { s4, edge }), Catalogue, 2000, null, joined).Cut == 0, "an end at the map's edge stays");
            RoadSubmission s5 = S("s5", "street", "a", "b", 0, 0, 100, 0), along = S("along", "alley", "far", "lost", 120, 6, 50, 3);
            Check(LostJoins.Apply(new RoadsPlan(new[] { s5, along }), Catalogue, 2000, null, joined).Cut == 0, "a road running alongside is not joined");
            RoadSubmission s6 = S("s6", "street", "a", "b", 0, 0, 100, 0), away = S("away", "alley", "far", "lost", 50, 60, 50, 12);
            Check(LostJoins.Apply(new RoadsPlan(new[] { s6, away }), Catalogue, 2000, null, joined).Cut == 0, "an end off the road's surface stays");
            return 10;
        }

        private static int APieceOfAStreetBlockMadeTwoWayIsABlockOfItsOwn()
        {
            // A one-way street planned as one block of two pieces; over the first piece its opposite carriageway lies on it.
            const string block = SurfaceStreets.BlockPrefix + "east";
            RoadSubmission first = B("east", block, "oneway", "a", "b", 0, 1.5, 100, 1.5), second = B("east", block, "oneway", "b", "c", 100, 1.5, 200, 1.5);
            RoadSubmission west = S("west", "oneway", "b", "a", 100, -1.5, 0, -1.5);
            var plan = new RoadsPlan(new[] { first, second, west, S("o", "street", "c", "d", 200, 0, 300, 0) });
            DoubledRoads.Result result = DoubledRoads.Apply(plan, Catalogue);
            Check(result.MadeTwoWay == 1 && first.PrefabId == "street" && !plan.Submissions.Contains(west), "the piece carries both directions: " + first.PrefabId);
            Check(second.PrefabId == "oneway" && second.PieceId == block, "the block's other piece keeps its type and block");
            Check(first.PieceId != block && SurfaceStreets.IsBlock(first), "the two-way piece is a block of its own: " + first.PieceId);
            return 3;
        }

        private static int APieceOfAnotherStreetStandsForOneLyingOnIt()
        {
            Func<RoadSubmission, string?> classOf = s => "residential";
            // Second Street lies on First Street for one block and goes on beyond it: First Street's piece stands for both.
            RoadSubmission first = S("first", "street", "a", "b", 0, 0, 100, 0, "First Street"), lying = S("lying", "oneway", "a", "b", 0, 2, 100, 2, "Second Street");
            RoadSubmission beyond = S("beyond", "oneway", "b", "c", 100, 2, 200, 40, "Second Street");
            var plan = new RoadsPlan(new[] { first, lying, beyond });
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, "road lying", string.Empty, 1) };
            DoubledRoads.Result result = DoubledRoads.Apply(plan, Catalogue, report, null, classOf);
            Check(result.Pairs == 1 && plan.Submissions.Count == 2 && plan.Submissions.Contains(first) && plan.Submissions.Contains(beyond), "the piece lying on the other street is built as one with it");
            Check(report[0].Outcome == Outcome.Approximated && report[0].Reason.Contains("road first"), "the report names the street that stands for it: " + report[0].Reason);
            // The same without the piece beyond: the street would be gone from the map, so both stay.
            RoadSubmission f2 = S("f2", "street", "a", "b", 0, 0, 100, 0, "First Street"), l2 = S("l2", "oneway", "a", "b", 0, 2, 100, 2, "Second Street");
            var only = new RoadsPlan(new[] { f2, l2 });
            Check(DoubledRoads.Apply(only, Catalogue, null, null, classOf).Pairs == 0 && only.Submissions.Count == 2, "a street's only piece is never left out for another street");
            return 3;
        }

        private static int ADeadEndOfTheMapIsDrawnBackOffARoad()
        {
            Func<string, string, bool> joined = (node, road) => false;
            // An aisle that joins nothing on the map ends 1 m across a 12 m street's centre line.
            RoadSubmission street = S("street", "street", "a", "b", 0, 0, 100, 0), aisle = S("aisle", "alley", "far", "end", 50, 60, 50, -1);
            var plan = new RoadsPlan(new[] { street, aisle });
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, "road street", string.Empty, 1), new ReportEntry(Outcome.Built, "road aisle", string.Empty, 1) };
            LostJoins.Result result = LostJoins.Apply(plan, Catalogue, 2000, report, joined);
            Check(result.DrawnBack == 1 && result.Cut == 0 && plan.Submissions.Count == 2 && aisle.EndEndpoint == "end", "the dead end is drawn back and stays a dead end: " + result.DrawnBack);
            // Half the street (6 m), half the aisle (3 m) and the clear half metre.
            Check(aisle.End.X == 50 && aisle.End.Z >= 9.5 && aisle.End.Z < 10.3, "it ends clear of the street's surface: z " + aisle.End.Z);
            Check(report[0].Outcome == Outcome.Built && report[1].Outcome == Outcome.Approximated && report[1].Reason.Contains("drawn back"), "the report says so for the aisle only: " + report[1].Reason);
            Check(result.Note().StartsWith("Dead ends on a road: 1 ", StringComparison.Ordinal), "the Layer note counts it: " + result.Note());
            // An aisle too short to draw back stays as it is.
            RoadSubmission s2 = S("s2", "street", "a", "b", 0, 0, 100, 0), stub = S("stub", "alley", "far", "end", 50, 12, 50, -1);
            Check(LostJoins.Apply(new RoadsPlan(new[] { s2, stub }), Catalogue, 2000, null, joined).DrawnBack == 0 && stub.End.Z == -1, "a dead end too short to draw back stays");
            return 5;
        }

        // A piece of a street block (several pieces under one id).
        private static RoadSubmission B(string source, string piece, string prefab, string a, string b, double ax, double az, double bx, double bz) =>
            new RoadSubmission("road " + source, source, piece, prefab, a, b, new RoadPoint(ax, az),
                new RoadPoint(ax + (bx - ax) / 3, az + (bz - az) / 3), new RoadPoint(ax + (bx - ax) * 2 / 3, az + (bz - az) * 2 / 3), new RoadPoint(bx, bz), "Main Street");

        // Every test road is a piece of "Main Street" unless it is given another name.
        private static RoadSubmission S(string id, string prefab, string a, string b, double ax, double az, double bx, double bz, string name = "Main Street") =>
            new RoadSubmission("road " + id, id, id, prefab, a, b, new RoadPoint(ax, az),
                new RoadPoint(ax + (bx - ax) / 3, az + (bz - az) / 3), new RoadPoint(ax + (bx - ax) * 2 / 3, az + (bz - az) * 2 / 3), new RoadPoint(bx, bz), name);

        // A 100 m road between (0,0) and (100,0) bowed sideways (its handles at the given offset).
        private static RoadSubmission Bowed(string id, string prefab, string a, string b, double bow)
        {
            bool forward = a == "a";
            double ax = forward ? 0 : 100, bx = forward ? 100 : 0;
            return new RoadSubmission("road " + id, id, id, prefab, a, b, new RoadPoint(ax, 0),
                new RoadPoint(ax + (bx - ax) / 3, bow * 4 / 3), new RoadPoint(ax + (bx - ax) * 2 / 3, bow * 4 / 3), new RoadPoint(bx, 0));
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException("Doubled roads: " + what);
        }
    }
}
