using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Road names Layer through the plan seam: each road submission carries its source road's
    /// street name, and the Road names report counts what the game ended up showing.
    /// </summary>
    internal static class RoadNamesTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await RoadNamesNeedTheRoadsLayer();
            checks += StreetsTakeTheNameCoveringMostLength();
            checks += await DavisSubmissionsCarryTheirStreetNames();
            checks += AnEdgeTheGameJoinedAcrossTwoPiecesIsFoundOnBoth();
            checks += ARefusedRoadIsReportedAsNotBuiltNotAsNotFound();
            checks += ACrossingStreetNeverNamesTheRoadItCrosses();
            checks += await DavisFifthStreetIsNotNamedOakAvenue();
            checks += TheReportSaysBuiltOnlyWhereTheGameShowsTheName();
            checks += UnnamedRampsAreNamedFromTheirSignposts();
            checks += TheReportCountsDerivedNamesAndRoadsWithoutAName();
            checks += EveryStreetOfImportedRoadsGetsANameOrNoLabel();
            checks += TheReportCountsRoadsWithoutANameAsTheGameShowsThem();
            Console.WriteLine("Road names tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> RoadNamesNeedTheRoadsLayer()
        {
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.RoadNames }, TestPlaces.Davis.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, new NoSourceData(), null, CancellationToken.None);
            LayerReport names = result.Report.Layers.Single(l => l.Layer == Layer.RoadNames);
            Check(result.Plan.RoadNames == null, "without roads there are no road names to apply");
            Check(names.Skipped == 1 && names.Entries.Single().Reason.IndexOf("Roads", StringComparison.Ordinal) >= 0,
                "road names without the Roads Layer are skipped with a reason: " + string.Join("; ", names.Entries.Select(e => e.Reason)));
            return 2;
        }

        // The game joins built roads into streets; a street gets one name.
        private static int StreetsTakeTheNameCoveringMostLength()
        {
            RoadSubmission main1 = Piece("osm:way:1", "Main Street", "1a");
            RoadSubmission main2 = Piece("osm:way:1", "Main Street", "1b");
            RoadSubmission oak = Piece("osm:way:2", "Oak Avenue", "2a");
            RoadSubmission elm1 = Piece("osm:way:3", "Elm Street", "3a");
            RoadSubmission elm2 = Piece("osm:way:3", "Elm Street", "3b");
            RoadSubmission unnamed = Piece("osm:way:4", string.Empty, "4a");
            var roads = new RoadsPlan(new[] { main1, main2, oak, elm1, elm2, unnamed });
            ImportReport planned = new ImportReport(new[] { new LayerReport(Layer.RoadNames, RoadNamesReport.Planned(roads)) });
            Check(planned.Layers[0].Entries.Count == 4 && planned.Layers[0].Entries.Count(e => e.Feature.Contains("no name")) == 1,
                "each named source road is one feature of the Road names Layer, unnamed roads one summary entry");

            var street = new GameStreet(new[] { new StreetPiece(main1, 120), new StreetPiece(main2, 80), new StreetPiece(oak, 150), new StreetPiece(unnamed, 500) });
            Check(street.Name == "Main Street", "a street takes the source name covering the greatest length (200 m Main Street over 150 m Oak Avenue): " + street.Name);
            var elmStreet = new GameStreet(new[] { new StreetPiece(elm1, 50) });

            ImportReport applied = planned.WithRoadNames(roads, new[] { street, elmStreet });
            IReadOnlyList<ReportEntry> entries = applied.Layers.Single(l => l.Layer == Layer.RoadNames).Entries;
            Check(Entry(entries, "Main Street").Outcome == Outcome.Built, "the road whose name the street took is built");
            ReportEntry oakEntry = Entry(entries, "Oak Avenue");
            Check(oakEntry.Outcome == Outcome.Approximated && oakEntry.Reason.Contains("Main Street"), "a road inside a street named otherwise is approximated, naming the street: " + oakEntry.Reason);
            ReportEntry elmEntry = Entry(entries, "Elm Street");
            Check(elmEntry.Outcome == Outcome.Approximated, "a road named on only some of its pieces is approximated: " + elmEntry.Reason);

            ImportReport missing = planned.WithRoadNames(roads, new[] { street });
            ReportEntry lost = Entry(missing.Layers.Single(l => l.Layer == Layer.RoadNames).Entries, "Elm Street");
            Check(lost.Outcome == Outcome.Skipped && lost.Reason.Length > 0, "a road not found in the game is skipped with a reason: " + lost.Reason);

            ImportReport failed = planned.WithRoadNames(roads, Array.Empty<GameStreet>(), "the name system was not available");
            Check(failed.Layers.Single(l => l.Layer == Layer.RoadNames).Entries.All(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("the name system was not available")),
                "a naming failure skips every name with the failure as reason");
            return 7;
        }

        private static async Task<int> DavisSubmissionsCarryTheirStreetNames()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            OsmMainRoads? osm = recorded == null ? null : await OsmMainRoads.ReadAsync(TestPlaces.Davis, recorded);
            if (recorded == null) return 0;
            if (osm == null) return PlaceSuites.Skip(TestPlaces.SuiteName(TestPlaces.Davis), TestPlaces.Davis, "road recording");

            ImportRequest request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Roads, Layer.RoadNames }, TestPlaces.Davis.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.MainRoads
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("Davis roads were not planned");
            Dictionary<string, OsmWay> ways = osm.Ways.ToDictionary(w => "osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture));

            int named = 0, split = 0, derived = 0;
            foreach (IGrouping<string, RoadSubmission> road in plan.Submissions.GroupBy(s => s.SourceId))
            {
                string expected = ways[road.Key].Name;
                // An unnamed ramp may be named from its signposts (ticket #117).
                if (expected.Length == 0 && plan.DerivedNameSources.Contains(road.Key)) { derived++; continue; }
                foreach (RoadSubmission s in road)
                    Check(s.Name == expected, road.Key + " piece " + s.PieceId + " carries the source name '" + expected + "', not '" + s.Name + "'");
                if (expected.Length == 0) continue;
                named++;
                if (road.Select(s => s.PieceId).Distinct().Count() > 1) split++;
            }
            Check(named > 100, "more than a hundred named Davis main roads were checked (" + named + ")");
            Check(split > 20, "names were checked on more than twenty roads split at junctions (" + split + ")");
            // Davis has no main road tagged with a route number but no name; the rule's worked example:
            Check(RoadNamesReport.StreetName(" ", "I 80;US 40") == "I 80 / US 40" && RoadNamesReport.StreetName("Russell Boulevard", "CR 32") == "Russell Boulevard",
                "an unnamed numbered road is named by its route numbers; a name tag wins over the number");

            LayerReport names = result.Report.Layers.Single(l => l.Layer == Layer.RoadNames);
            int perRoad = names.Entries.Count(e => !e.Feature.Contains("no name"));
            Check(perRoad == named + derived && names.Built == named, "the Road names Layer lists each named road once, planned as built, and each signpost-named ramp as approximated ("
                + perRoad + " of " + named + " + " + derived + ")");
            Check(result.Plan.RoadNames != null, "the plan asks the Mod to apply road names");
            return 6;
        }

        // The game merges two edges of one road type at an existing node into one edge (up to 200 m,
        // Game.Tools NodeReductionSystem), so one built edge can run along two planned pieces.
        private static int AnEdgeTheGameJoinedAcrossTwoPiecesIsFoundOnBoth()
        {
            RoadSubmission west = Straight("osm:way:1", "Main Street", "1a", 0, 100);
            RoadSubmission east = Straight("osm:way:2", "Main Street", "2a", 100, 220);
            RoadSubmission cross = new RoadSubmission("road osm:way:3 Oak Avenue (tertiary)", "osm:way:3", "3a", "prefab", "n100", "n3",
                new RoadPoint(100, 0), new RoadPoint(100, 30), new RoadPoint(100, 60), new RoadPoint(100, 90), "Oak Avenue");
            var matcher = new BuiltEdgeMatcher(new[] { west, east, cross });

            IReadOnlyList<StreetPiece> joined = matcher.Match(Line(40, 160));
            Check(joined.Count == 2 && joined.Any(p => p.Submission == west) && joined.Any(p => p.Submission == east),
                "an edge from 40 m to 160 m lies on the west and east pieces, not on the crossing road: " + string.Join(", ", joined.Select(p => p.Submission.PieceId)));
            Check(joined.All(p => Math.Abs(p.LengthMetres - 60) < 2.5), "each piece is credited with the length of the edge along it (60 m): "
                + string.Join(", ", joined.Select(p => p.LengthMetres.ToString("0.0", CultureInfo.InvariantCulture))));

            IReadOnlyList<StreetPiece> own = matcher.Match(Line(0, 100));
            Check(own.Count == 1 && own[0].Submission == west, "an edge ending at a junction lies on its own piece only");
            Check(matcher.Match(Line(0, 100, 6)).Count == 0, "an edge 6 m beside the planned road is on no piece");
            return 4;
        }

        private static int ARefusedRoadIsReportedAsNotBuiltNotAsNotFound()
        {
            RoadSubmission main = Piece("osm:way:1", "Main Street", "1a");
            RoadSubmission elm1 = Piece("osm:way:3", "Elm Street", "3a");
            RoadSubmission elm2 = Piece("osm:way:3", "Elm Street", "3b");
            RoadSubmission pine = Piece("osm:way:4", "Pine Street", "4a");
            var roads = new RoadsPlan(new[] { main, elm1, elm2, pine });
            ImportReport planned = new ImportReport(new[] { new LayerReport(Layer.RoadNames, RoadNamesReport.Planned(roads)) });
            var refusals = new[] { new RoadRefusal(main, "the game refused it: invalid shape"), new RoadRefusal(elm2, "the game refused it: in water") };
            IReadOnlyList<ReportEntry> entries = planned.WithRoadNames(roads, new[] { new GameStreet(new[] { new StreetPiece(elm1, 50) }) }, refusals: refusals)
                .Layers.Single(l => l.Layer == Layer.RoadNames).Entries;

            ReportEntry mainEntry = Entry(entries, "Main Street");
            Check(mainEntry.Outcome == Outcome.Skipped && mainEntry.Reason.Contains("the game refused the road") && !mainEntry.Reason.Contains("not found"),
                "a road the game refused is not named because it was not built: " + mainEntry.Reason);
            ReportEntry elmEntry = Entry(entries, "Elm Street");
            Check(elmEntry.Outcome == Outcome.Built, "a road named on all its built pieces is named; its refused piece is the Roads Layer's to report: " + elmEntry.Outcome + " " + elmEntry.Reason);
            ReportEntry pineEntry = Entry(entries, "Pine Street");
            Check(pineEntry.Outcome == Outcome.Skipped && pineEntry.Reason.Contains("not found"), "a built road missing from the game's streets is still not found: " + pineEntry.Reason);
            return 3;
        }

        // The game joins edges at a node by the straightest mutual continuation of one aggregate type
        // (Game.Net.AggregateSystem, 1.6.4f1), whatever their names. Where a divided road's carriageways
        // meet a side street ending in a T (Oak Avenue at Russell Boulevard, Davis), the side street
        // can be joined to one carriageway and the whole road then took the side street's name.
        private static int ACrossingStreetNeverNamesTheRoadItCrosses()
        {
            // Russell Boulevard runs west-east through node "n0"; Oak Avenue ends there from the north.
            RoadSubmission russellWest = Straight("osm:way:10", "Russell Boulevard", "10a", -300, 0);
            RoadSubmission russellEast = Straight("osm:way:11", "Russell Boulevard", "11a", 0, 300);
            RoadSubmission fifth = Straight("osm:way:12", "5th Street", "12a", 300, 500);
            RoadSubmission oak = new RoadSubmission("road osm:way:13 Oak Avenue (tertiary)", "osm:way:13", "13a", "prefab", "n0", "n13",
                new RoadPoint(0, 0), new RoadPoint(0, 200), new RoadPoint(0, 400), new RoadPoint(0, 600), "Oak Avenue");
            var namer = new StreetNamer(new RoadsPlan(new[] { russellWest, russellEast, fifth, oak }));

            // The game's street: Oak Avenue turning into Russell Boulevard east and on into 5th Street.
            GameStreet turned = namer.Street(new[] { new StreetPiece(oak, 600), new StreetPiece(russellEast, 300), new StreetPiece(fifth, 200) });
            Check(turned.Name == "Russell Boulevard",
                "Oak Avenue (600 m) ends at Russell Boulevard, which runs on past the junction: it never names the road it meets; the longest other name does: " + turned.Name);

            // A plain name change along one road (Russell Boulevard becomes 5th Street) still goes by length.
            GameStreet renamed = namer.Street(new[] { new StreetPiece(russellEast, 300), new StreetPiece(fifth, 200) });
            Check(renamed.Name == "Russell Boulevard", "where one road changes name, the name covering the greater length wins: " + renamed.Name);
            GameStreet renamedLonger = namer.Street(new[] { new StreetPiece(russellEast, 100), new StreetPiece(fifth, 200) });
            Check(renamedLonger.Name == "5th Street", "the longer of two names along one road wins: " + renamedLonger.Name);

            // A street made only of a side street keeps its name.
            GameStreet onlyOak = namer.Street(new[] { new StreetPiece(oak, 600) });
            Check(onlyOak.Name == "Oak Avenue", "a street of one road takes its name: " + onlyOak.Name);
            return 4;
        }

        // Ticket #72: in the Davis Streets run of 2026-11-12 the game joined Oak Avenue, which ends at
        // divided Russell Boulevard (node osm:node:95714496), to Russell's eastbound carriageway and on
        // along 5th Street past G Street; the street took the name "Oak Avenue". The street rebuilt
        // here from the plan: every Oak Avenue piece south of the alley at its north end, Russell
        // Boulevard's eastbound pieces from Oak Avenue to the merged 5th Street, and 5th Street to
        // past G Street.
        private static async Task<int> DavisFifthStreetIsNotNamedOakAvenue()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (recorded == null) return PlaceSuites.Skip(TestPlaces.SuiteName(TestPlaces.Davis), TestPlaces.Davis, "road recording");
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Roads, Layer.RoadNames }, TestPlaces.Davis.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Streets
            };
            RoadsPlan plan = (await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None)).Plan.Roads
                ?? throw new Exception("Davis roads were not planned");

            static double Length(RoadSubmission s) => Math.Sqrt(Math.Pow(s.End.X - s.Start.X, 2) + Math.Pow(s.End.Z - s.Start.Z, 2));
            var oneWay = new HashSet<string>(request.RoadCatalogue.Types.Where(t => t.OneWay).Select(t => t.PrefabId), StringComparer.Ordinal);
            StreetPiece[] pieces = plan.Submissions.Where(s =>
                    (s.Name == "Oak Avenue" && Math.Max(s.Start.Z, s.End.Z) < 1690)
                    // (Eastbound, or two-way where the two carriageways lay on each other and are one road since 2026-12-03.)
                    || (s.Name == "Russell Boulevard" && (s.End.X > s.Start.X || !oneWay.Contains(s.PrefabId)) && Math.Min(s.Start.X, s.End.X) >= -1074 && Math.Max(s.Start.X, s.End.X) <= -428)
                    || (s.Name == "5th Street" && Math.Min(s.Start.X, s.End.X) >= -429 && Math.Max(s.Start.X, s.End.X) <= 526))
                .Select(s => new StreetPiece(s, Length(s))).ToArray();
            double Of(string name) => pieces.Where(p => p.Submission.Name == name).Sum(p => p.LengthMetres);
            Check(Of("Oak Avenue") > 1400 && Of("Russell Boulevard") > 500 && Of("5th Street") > 800,
                "the rebuilt street holds Oak Avenue, Russell Boulevard and 5th Street (" + Of("Oak Avenue").ToString("0", CultureInfo.InvariantCulture) + " / "
                + Of("Russell Boulevard").ToString("0", CultureInfo.InvariantCulture) + " / " + Of("5th Street").ToString("0", CultureInfo.InvariantCulture) + " m)");
            Check(new GameStreet(pieces).Name == "Oak Avenue", "by length alone Oak Avenue, the longest single name, wins (the bug)");
            Check(pieces.Any(p => p.Submission.StartEndpoint == "osm:node:95714496:family:road" || p.Submission.EndEndpoint == "osm:node:95714496:family:road"),
                "the street passes the Oak Avenue / Russell Boulevard junction");
            GameStreet street = new StreetNamer(plan).Street(pieces);
            Check(street.Name == "5th Street", "Oak Avenue ends at Russell Boulevard, so it does not name it; 5th Street, the longer remaining name, does: " + street.Name
                + " (" + Of("Russell Boulevard").ToString("0", CultureInfo.InvariantCulture) + " / " + Of("5th Street").ToString("0", CultureInfo.InvariantCulture) + " m)");
            return 4;
        }

        // The Mod reads each street back from the game after naming it: the game may have joined it
        // into another street since, which carries that street's name.
        private static int TheReportSaysBuiltOnlyWhereTheGameShowsTheName()
        {
            RoadSubmission main = Piece("osm:way:1", "Main Street", "1a");
            RoadSubmission oak = Piece("osm:way:2", "Oak Avenue", "2a");
            RoadSubmission elm = Piece("osm:way:3", "Elm Street", "3a");
            var roads = new RoadsPlan(new[] { main, oak, elm });
            ImportReport planned = new ImportReport(new[] { new LayerReport(Layer.RoadNames, RoadNamesReport.Planned(roads)) });

            GameStreet chosen = new GameStreet(new[] { new StreetPiece(main, 200), new StreetPiece(oak, 100) });
            GameStreet shownOak = chosen.AsShown("Oak Avenue");
            Check(chosen.Name == "Main Street" && shownOak.Name == "Main Street" && shownOak.Shown == "Oak Avenue", "the street keeps the name chosen and the name shown apart");
            GameStreet unnamed = new GameStreet(new[] { new StreetPiece(elm, 50) }).AsShown(GameStreet.NoLabel);

            IReadOnlyList<ReportEntry> entries = planned.WithRoadNames(roads, new[] { shownOak, unnamed }).Layers.Single(l => l.Layer == Layer.RoadNames).Entries;
            ReportEntry mainEntry = Entry(entries, "Main Street");
            Check(mainEntry.Outcome == Outcome.Approximated && mainEntry.Reason.Contains("shows \"Oak Avenue\""),
                "a road whose street the game shows under another name is approximated with the name shown: " + mainEntry.Outcome + " " + mainEntry.Reason);
            Check(Entry(entries, "Oak Avenue").Outcome == Outcome.Built, "a road whose street shows its own name is built, whichever name was chosen");
            ReportEntry elmEntry = Entry(entries, "Elm Street");
            Check(elmEntry.Outcome == Outcome.Approximated && elmEntry.Reason.Contains("no name"), "a street the game shows without our name approximates its roads: " + elmEntry.Reason);
            return 4;
        }

        // Ticket #117 (Honolulu, 2026-11-14): unnamed ramps showed the game's random street names
        // ("Bluebell Street" on the Pali Highway ramp to H-1). A ramp without a name is named from
        // its signpost tags; any other road without a name or route number gets no name.
        private static int UnnamedRampsAreNamedFromTheirSignposts()
        {
            static string Name(params (string Key, string Value)[] tags) =>
                RoadNamesReport.StreetName(new WorldEngine.Core.Transport.TransportWay(1, new long[] { 1, 2 }, tags.Select(t => new WorldEngine.Core.Transport.TransportTag(t.Key, t.Value))));

            Check(Name(("highway", "motorway_link"), ("destination:ref", "H-1 West")) == "Ramp to H-1 West", "a ramp signed to a route is named after it: " + Name(("highway", "motorway_link"), ("destination:ref", "H-1 West")));
            Check(Name(("highway", "trunk_link"), ("destination:ref", "H-1 West;H-2"), ("destination", "Pearl City")) == "Ramp to H-1 West / H-2",
                "route numbers win over place names, at most two joined by \" / \"");
            Check(Name(("highway", "motorway_link"), ("junction:ref", "21A"), ("destination", "Pali Highway;Kailua")) == "Exit 21A to Pali Highway",
                "an exit number leads, with the first signed destination: " + Name(("highway", "motorway_link"), ("junction:ref", "21A"), ("destination", "Pali Highway;Kailua")));
            Check(Name(("highway", "motorway_link"), ("junction:ref", "21A")) == "Exit 21A", "an exit number alone names the exit");
            Check(Name(("highway", "primary_link"), ("ref", "61")) == "61 ramp", "a ramp with only a route number is that route's ramp");
            Check(Name(("highway", "motorway_link")) == string.Empty, "a ramp without any signpost tag gets no name");
            Check(Name(("highway", "motorway_link"), ("name", "Ala Moana Offramp"), ("destination:ref", "H-1")) == "Ala Moana Offramp", "a name tag always wins");
            Check(Name(("highway", "service")) == string.Empty && Name(("highway", "service"), ("destination", "Airport")) == string.Empty,
                "a road that is not a ramp is never named from signposts");
            Check(Name(("highway", "primary"), ("ref", "HI 61")) == "HI 61", "an unnamed numbered road keeps its route number");
            Check(RoadNamesReport.HasDerivedName(new WorldEngine.Core.Transport.TransportWay(1, new long[] { 1, 2 }, new[] { new WorldEngine.Core.Transport.TransportTag("highway", "motorway_link"), new WorldEngine.Core.Transport.TransportTag("junction:ref", "21A") }))
                && !RoadNamesReport.HasDerivedName(new WorldEngine.Core.Transport.TransportWay(1, new long[] { 1, 2 }, new[] { new WorldEngine.Core.Transport.TransportTag("highway", "primary"), new WorldEngine.Core.Transport.TransportTag("ref", "HI 61") })),
                "only signpost names count as derived");
            return 10;
        }

        private static int TheReportCountsDerivedNamesAndRoadsWithoutAName()
        {
            RoadSubmission main = Piece("osm:way:1", "Main Street", "1a");
            RoadSubmission ramp = Piece("osm:way:2", "Ramp to H-1 West", "2a");
            RoadSubmission alley1 = Piece("osm:way:3", string.Empty, "3a");
            RoadSubmission alley2 = Piece("osm:way:3", string.Empty, "3b");
            RoadSubmission drive = Piece("osm:way:4", string.Empty, "4a");
            var roads = new RoadsPlan(new[] { main, ramp, alley1, alley2, drive }, derivedNameSources: new[] { "osm:way:2" });
            ImportReport planned = new ImportReport(new[] { new LayerReport(Layer.RoadNames, RoadNamesReport.Planned(roads)) });
            IReadOnlyList<ReportEntry> before = planned.Layers[0].Entries;
            ReportEntry none = before.Single(e => e.Feature.Contains("no name"));
            Check(none.Outcome == Outcome.Skipped && none.Count == 2 && none.Reason.Contains("random"),
                "the two roads with no name are one summary entry, shown without the game's random names: " + none.Count + " " + none.Reason);

            IReadOnlyList<ReportEntry> after = planned.WithRoadNames(roads, new[]
            {
                new GameStreet(new[] { new StreetPiece(main, 100) }),
                new GameStreet(new[] { new StreetPiece(ramp, 100) }),
                new GameStreet(new[] { new StreetPiece(alley1, 40), new StreetPiece(alley2, 40), new StreetPiece(drive, 30) }).AsShown(GameStreet.NoLabel)
            }).Layers[0].Entries;
            ReportEntry rampEntry = Entry(after, "Ramp to H-1 West");
            Check(rampEntry.Outcome == Outcome.Approximated && rampEntry.Reason.Contains("signpost"),
                "a ramp the game shows with its derived name is approximated, saying the name came from its signposts: " + rampEntry.Outcome + " " + rampEntry.Reason);
            Check(Entry(after, "Main Street").Outcome == Outcome.Built, "a real name shown is built");
            Check(after.Single(e => e.Feature.Contains("no name")).Count == 2, "the summary of roads with no name stays after naming");
            return 4;
        }

        // Ticket-129 (Atlanta, 2026-11-15): unnamed ramps kept the game's random names ("Pine Highway").
        // A street was left unlabelled whenever one of its edges lay on no planned piece, and a street
        // none of whose edges matched was never seen. Only a road that was on the map before the
        // Import keeps a street from being labelled.
        private static int EveryStreetOfImportedRoadsGetsANameOrNoLabel()
        {
            RoadSubmission main = Straight("osm:way:1", "Main Street", "1a", 0, 100);
            RoadSubmission ramp = Straight("osm:way:2", string.Empty, "2a", 200, 300);
            RoadSubmission alley = Straight("osm:way:3", string.Empty, "3a", 400, 500);
            var roads = new RoadsPlan(new[] { main, ramp, alley });
            // One road on the map before the Import, from x 600 to 700.
            var before = new RoadsBeforeImport(new[] { new[] { new RoadPoint(600, 0), new RoadPoint(633, 0), new RoadPoint(667, 0), new RoadPoint(700, 0) } });
            var streets = new ImportStreets<int>(roads, before);

            streets.Add(1, Line(0, 100));            // Main Street
            streets.Add(2, Line(200, 300));          // the unnamed ramp
            streets.Add(2, Line(300, 320, 4));       // a piece the game built 4 m off any planned road
            streets.Add(3, Line(1000, 1100, 50));    // a street of the Import's no edge of which matched
            streets.Add(4, Line(400, 500));          // the unnamed alley ...
            streets.Add(4, Line(600, 650));          // ... joined to the road from before
            streets.Add(5, Line(650, 700));          // a street only of the road from before

            var labels = streets.Streets().ToDictionary(s => s.Street, s => s.Label);
            Check(labels[1] == "Main Street", "a named street takes its name: " + labels[1]);
            Check(labels[2] == GameStreet.NoLabel, "an unnamed street shows no label, though one of its edges lies on no planned piece");
            Check(labels[3] == GameStreet.NoLabel, "a street of the Import none of whose edges matched a planned piece shows no label, not a random name");
            Check(labels.ContainsKey(4) && labels[4] == null, "an unnamed street also holding a road from before the Import keeps the game's name");
            Check(!labels.ContainsKey(5), "a street only of roads from before the Import is not the Import's");
            Check(before.Holds(Line(610, 690)) && !before.Holds(Line(500, 620)), "an edge lies on a road from before when most of it runs along one");
            return 6;
        }

        // The report says what the game shows: no label, another road's name, or its random name.
        private static int TheReportCountsRoadsWithoutANameAsTheGameShowsThem()
        {
            RoadSubmission main = Piece("osm:way:1", "Main Street", "1a");
            RoadSubmission hidden = Piece("osm:way:2", string.Empty, "2a");
            RoadSubmission joined = Piece("osm:way:3", string.Empty, "3a");
            RoadSubmission random = Piece("osm:way:4", string.Empty, "4a");
            RoadSubmission lost = Piece("osm:way:5", string.Empty, "5a");
            RoadSubmission refused = Piece("osm:way:6", string.Empty, "6a");
            var roads = new RoadsPlan(new[] { main, hidden, joined, random, lost, refused });
            ImportReport planned = new ImportReport(new[] { new LayerReport(Layer.RoadNames, RoadNamesReport.Planned(roads)) });
            IReadOnlyList<ReportEntry> after = planned.WithRoadNames(roads, new[]
            {
                new GameStreet(new[] { new StreetPiece(main, 100), new StreetPiece(joined, 20) }).AsShown("Main Street"),
                new GameStreet(new[] { new StreetPiece(hidden, 50) }).AsShown(GameStreet.NoLabel),
                new GameStreet(new[] { new StreetPiece(random, 50) }).AsShown(null)
            }, refusals: new[] { new RoadRefusal(refused, "the game refused it: in water") }).Layers[0].Entries;

            ReportEntry Unnamed(string part) => after.Single(e => e.Feature.Contains("no name") && e.Reason.Contains(part));
            Check(Unnamed("shown without a name").Count == 1 && Unnamed("shown without a name").Outcome == Outcome.Skipped, "one unnamed road shows no label");
            Check(Unnamed("joined").Count == 1 && Unnamed("joined").Outcome == Outcome.Approximated, "one unnamed road shows the name of the street it was joined into");
            Check(Unnamed("random street names on them").Count == 1, "one unnamed road shows the game's random name, and the report says so");
            Check(Unnamed("not found").Count == 1, "one unnamed road was not found in the game's streets");
            Check(Unnamed("refused").Count == 1, "one unnamed road was not built");
            Check(Entry(after, "Main Street").Outcome == Outcome.Built, "a named road shown with its name is built");

            ReportEntry randomNamed = Entry(planned.WithRoadNames(roads, new[] { new GameStreet(new[] { new StreetPiece(main, 100) }).AsShown(null) }).Layers[0].Entries, "Main Street");
            Check(randomNamed.Outcome == Outcome.Approximated && randomNamed.Reason.Contains("random"), "a named road the game shows with its random name says so: " + randomNamed.Reason);
            return 7;
        }

        private static RoadSubmission Straight(string sourceId, string name, string pieceId, double from, double to) =>
            new RoadSubmission("road " + sourceId + " " + name + " (tertiary)", sourceId, pieceId, "prefab", "n" + from.ToString(CultureInfo.InvariantCulture), "n" + to.ToString(CultureInfo.InvariantCulture),
                new RoadPoint(from, 0), new RoadPoint(from + (to - from) / 3, 0), new RoadPoint(from + 2 * (to - from) / 3, 0), new RoadPoint(to, 0), name);

        private static RoadPoint[] Line(double from, double to, double z = 0) =>
            Enumerable.Range(0, 33).Select(i => new RoadPoint(from + (to - from) * i / 32d, z)).ToArray();

        private static ReportEntry Entry(IEnumerable<ReportEntry> entries, string name) =>
            entries.Single(e => e.Feature.IndexOf(name, StringComparison.Ordinal) >= 0);

        private static RoadSubmission Piece(string sourceId, string name, string pieceId)
        {
            var p = new RoadPoint(0, 0);
            return new RoadSubmission("road " + sourceId + " " + name + " (tertiary)", sourceId, pieceId, "prefab", pieceId + ":s", pieceId + ":e", p, p, p, p, name);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class NoSourceData : ISourceData
        {
            public Task<SourceResponse> FetchAsync(WorldEngine.Core.Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                Task.FromResult(SourceResponse.Failed(null, "network unreachable"));
        }
    }
}
