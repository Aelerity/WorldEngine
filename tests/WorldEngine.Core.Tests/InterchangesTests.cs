using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Interchanges and stacked roads (ticket #78), through the plan seam: the clean-up made for
    /// ground streets does not move the ends of ramps and decks, ramps leave and join a deck at their
    /// mapped angle, a motorway piece is not absorbed across levels, and San Francisco's Central
    /// Freeway interchange at 13th Street keeps its ramps on the deck.
    /// </summary>
    internal static class InterchangesTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += CountsMissingTrafficAtOneWayJoins();
            checks += await AJunctionMergeKeepsTheRampEndWhereItIs();
            checks += await ARampLeavesARaisedMotorwayAtItsMappedAngle();
            checks += await UnnamedDecksSideBySideGetOneHeight();
            checks += await SanFranciscoCentralFreewayAt13thStreet();
            checks += await ABridgeEndingAtAStreetJunctionComesDownToIt();
            checks += AGradedRampClearsTheLowerMappedDeck();
            checks += AGradedRampClearsTheLowerMappedDeck(interchange: true);
            checks += await DecksSplittingAtAShallowAngleGetFirstPiecesPastTheirOverlap();
            // (Before ticket #87: San Francisco 16, Monaco 45. Most left are next to tunnels left out,
            // pieces dropped after planning, and garage ramps ending underground. Ticket #88 leaves out a
            // tunnel whose ramp cannot come back up at a dead end: Monaco 34 to 22.)
            // (Ticket #110: 140 to 152. The US 101 ramp onto I 80 now reaches I 80, which brings the bridge plan's
            // Central Freeway junction east of it 4 m lower, so it stands 3-6 m over the parallel ramp 394691481.
            // The owner's own SF frame went from 159 to 160 clearance conflicts.)
            // (Ticket #119: 152 to 157. Divided avenues are no longer merged where a motorway ramp ends on one
            // carriageway (Bayshore, Potrero, San Jose Avenue at US 101 / I 280); the ramps planned around the
            // separate carriageways bring 5 deck pairs (Eisenhower, James Lick) 6.6-6.8 m apart, forced in game;
            // 159 once merged with overhaul's tickets 116 and 117.)
            checks += await DecksClearTheRoadsTheirOutlinesRunOver(TestPlaces.SanFrancisco, DetailLevel.Everything, 159);
            checks += await DecksClearTheRoadsTheirOutlinesRunOver(TestPlaces.Monaco, DetailLevel.Everything, 25);
            checks += await DecksClearTheRoadsTheirOutlinesRunOver(TestPlaces.Davis, DetailLevel.Streets, 0);
            checks += await DecksClearTheRoadsTheirOutlinesRunOver(TestPlaces.Amsterdam, DetailLevel.MainRoads, 55);
            // (Ticket #119: 6 to 7. San Jose Avenue is no longer merged where the I 280 ramp 309010737 ends on
            // one carriageway, so the ramp now rises to the San Jose Avenue deck and its other end stands 3.1 m
            // up where its tunnel 309010731 is left out, as it already was.)
            checks += await NoRaisedEndJoinsNothing(TestPlaces.SanFrancisco, 7);
            checks += await NoRaisedEndJoinsNothing(TestPlaces.Monaco, 22);
            checks += await SanFranciscoFreewayRampsReachTheirJoinsAndDecksClimbWithin20Percent();
            Console.WriteLine("Interchanges tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int CountsMissingTrafficAtOneWayJoins()
        {
            const string one = "RoadPrefab:Highway Oneway - 2 lanes";
            const string two = "RoadPrefab:Small Road";
            RoadSubmission[] roads =
            {
                FoldRepairTests.S("a", "a", one, "a", "head", -100, 0, 0, 0),
                FoldRepairTests.S("b", "b", one, "b", "head", 100, 0, 0, 0),
                FoldRepairTests.S("c", "c", one, "tail", "c", 0, 100, 100, 100),
                FoldRepairTests.S("d", "d", one, "tail", "d", 0, 100, -100, 100),
                FoldRepairTests.S("e", "e", one, "e", "merge", -100, 200, 0, 200),
                FoldRepairTests.S("f", "f", one, "merge", "f", 0, 200, 100, 200),
                FoldRepairTests.S("g", "g", one, "merge", "g", 0, 200, 100, 210),
                FoldRepairTests.S("h", "h", one, "h", "two-way", -100, 300, 0, 300),
                FoldRepairTests.S("i", "i", two, "i", "two-way", 100, 300, 0, 300)
            };
            var nodes = RoadLaneConnectivity.WithoutComplementaryDirection(roads, RoadsLayerTests.FixtureCatalogue()).ToDictionary(n => n.Endpoint);
            Check(nodes["head"].NeedsDeparture && nodes["head"].Roads.Count == 2, "two one-way roads arriving have no road to take traffic away");
            Check(!nodes["tail"].NeedsDeparture && nodes["tail"].Roads.Count == 2, "two one-way roads departing have no road to supply traffic");
            Check(nodes["a"].Roads.Count == 1 && !nodes.ContainsKey("merge"), "a one-way dead end is counted separately from a connected merge");
            Check(!nodes.ContainsKey("two-way"), "a two-way road can take or supply traffic at the junction");
            return 4;
        }

        private static int AGradedRampClearsTheLowerMappedDeck(bool interchange = false)
        {
            const string prefab = "RoadPrefab:Alley";
            RoadSubmission ramp = FoldRepairTests.S("ramp", "upper", prefab, "bank", "join", -100, 0, 0, 0);
            RoadSubmission deck = FoldRepairTests.S("deck", "upper", prefab, "join", "far", 0, 0, 100, 0);
            RoadSubmission lower = FoldRepairTests.S("lower", "lower", prefab, "south", "north", -9, -50, -9, 50);
            ramp.Level = deck.Level = 2;
            lower.Level = 1;
            ramp.EndHeightMetres = ramp.EndElevationMetres = deck.StartHeightMetres = deck.StartElevationMetres = 9;
            deck.EndHeightMetres = deck.EndElevationMetres = 14;
            double lowerHeight = interchange ? 5 : 2.5;
            lower.StartHeightMetres = lower.StartElevationMetres = lower.EndHeightMetres = lower.EndElevationMetres = lowerHeight;
            RoadsFinish.AddRetryParts(ramp, "test", 16.32, (_, _) => 0);
            var plan = new RoadsPlan(new[] { ramp, deck, lower }, 0, 0, 0);
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, ramp.Feature, "") };
            var catalogue = RoadsLayerTests.FixtureCatalogue();
            var levels = new Dictionary<string, int> { ["upper"] = 2, ["lower"] = 1 };
            Check(Clearance.Check(plan, catalogue, null, new List<ReportEntry>()).Count == 1,
                "the upper ramp's outline initially lacks clearance over the lower deck");
            Check(DeckClearance.Raise(plan, catalogue, null, report, new Dictionary<string, int>()).Cleared == 0,
                "the grade limit stays at its planned slope when the mapped order is unknown");
            HashSet<string>? links = null;
            if (interchange)
            {
                Check(DeckClearance.Raise(plan, catalogue, null, report, levels).Cleared == 0,
                    "the usual 12% allowance cannot clear the lower road");
                links = new HashSet<string> { ramp.SourceId };
                string stricter = catalogue.ToText().Replace("prefab=" + prefab + "\t", "prefab=" + prefab + "\tslope=0.12\t");
                var restrictedCatalogue = RoadCatalogue.Parse(stricter);
                Check(restrictedCatalogue.Types.Single(t => t.PrefabId == prefab).MaxSlope == 0.12
                    && RoadCatalogue.Parse(restrictedCatalogue.ToText()).Types.Single(t => t.PrefabId == prefab).MaxSlope == 0.12,
                    "the road's slope limit survives catalogue export and reload");
                Check(DeckClearance.Raise(plan, restrictedCatalogue, null, report, levels, links).Cleared == 0,
                    "a stricter road type's grade limit still prevents the repair");
            }
            var (cleared, left) = DeckClearance.Raise(plan, catalogue, null, report, levels, links);
            Check(cleared == 1 && left == 0, "the upper ramp clears the lower deck within the grade limit");
            if (interchange)
                Check(ramp.EndHeightMetres > 12, "the mapped interchange ramp uses more than the usual 12% allowance");
            Check(ramp.StartHeightMetres == 0 && ramp.EndHeightMetres <= (interchange ? 18 : 12)
                && ramp.EndHeightMetres == deck.StartHeightMetres && lower.EndHeightMetres == lowerHeight
                && ramp.EndEndpoint == deck.StartEndpoint,
                "the bank and lower deck stay in place and the existing join rises together");
            Check(ramp.RetryParts.Count == 2 && ramp.RetryParts[1].EndHeightMetres == ramp.EndHeightMetres
                && Math.Abs(ramp.RetryParts[0].EndHeightMetres - ramp.HeightAt(0.5)) < 0.01,
                "retry parts follow the same raised profile");
            Check(report.Single().Outcome == Outcome.Approximated && report.Single().Reason.Contains(lower.Feature),
                "the Import report identifies the deck the ramp clears");
            return interchange ? 10 : 6;
        }

        /// <summary>
        /// A motorway ramp comes down onto a primary road 10 m from a junction with a side street,
        /// closer than the game builds a piece between junctions: the two junctions become one at
        /// the ramp's end, so the ramp keeps its mapped end and the side street moves instead.
        /// </summary>
        private static async Task<int> AJunctionMergeKeepsTheRampEndWhereItIs()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 10, 0).Node(4, 300, 0)
                .Node(5, -200, 150).Node(6, -60, 40).Node(7, 10, -200)
                .Way(10, new[] { ("highway", "motorway_link"), ("oneway", "yes") }, 5, 6, 2)
                .Way(20, "primary", 1, 2, 3, 4)
                .Way(30, "secondary", 3, 7);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            Check(plan!.JunctionsMerged >= 1, "the two junctions 10 m apart are merged (" + plan.JunctionsMerged + "): " + string.Join("; ", plan.Submissions) + " | " + string.Join("; ", report.Entries.Select(e => e.Feature + " " + e.Reason)));
            RoadSubmission ramp = plan.Submissions.Where(s => s.SourceId == "osm:way:10").OrderBy(s => Distance(s.End, osm.At(0, 0))).First();
            Check(Distance(ramp.End, osm.At(0, 0)) < 0.01, "the ramp ends where it is mapped, not " + ramp.End);
            ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:10 ", StringComparison.Ordinal));
            Check(!entry.Reason.Contains("onto a merged junction"), "the ramp's end did not move: " + entry.Reason);
            RoadSubmission side = plan.Submissions.Single(s => s.SourceId == "osm:way:30");
            Check(Distance(side.Start, osm.At(0, 0)) < 0.01, "the side street meets the ramp's junction: " + side.Start);
            return 5;
        }

        /// <summary>
        /// A one-way motorway on a bridge over a street, and a ramp leaving it on the bridge 15
        /// degrees to the side: the ramp leaves the deck where it is mapped, at deck height, and
        /// near its mapped angle (a turn only where the game's invalid-shape rule needs one).
        /// </summary>
        private static async Task<int> ARampLeavesARaisedMotorwayAtItsMappedAngle()
        {
            double dz = Math.Tan(15 * Math.PI / 180);
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -800, 0).Node(2, -300, 0).Node(3, 0, 0).Node(4, 300, 0).Node(5, 800, 0)
                .Node(6, -150, -300).Node(7, -150, 300)
                .Node(8, 150, -150 * dz).Node(9, 300, -300 * dz).Node(10, 700, -300 * dz - 150)
                .Way(10, new[] { ("highway", "motorway"), ("oneway", "yes") }, 1, 2)
                .Way(11, new[] { ("highway", "motorway"), ("oneway", "yes"), ("bridge", "yes"), ("layer", "1") }, 2, 3, 4)
                .Way(12, new[] { ("highway", "motorway"), ("oneway", "yes") }, 4, 5)
                .Way(20, "primary", 6, 7)
                .Way(30, new[] { ("highway", "motorway_link"), ("oneway", "yes"), ("bridge", "yes"), ("layer", "1") }, 3, 8, 9)
                .Way(31, new[] { ("highway", "motorway_link"), ("oneway", "yes") }, 9, 10);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            Check(plan!.BridgesSkipped == 0, "both bridges are planned");
            RoadSubmission deck = plan.Submissions.Single(d => d.SourceId == "osm:way:11" && Distance(d.End, osm.At(0, 0)) < 0.01);
            RoadSubmission ramp = plan.Submissions.Single(s => s.SourceId == "osm:way:30" && s.StartEndpoint == deck.EndEndpoint);
            Check(Distance(ramp.Start, deck.End) < 0.01 && Math.Abs(ramp.StartElevationMetres - deck.EndElevationMetres) < 0.05 && deck.EndElevationMetres > 1,
                "the ramp leaves the deck where it is mapped, at deck height: " + ramp.Start + " " + ramp.StartElevationMetres + " m, deck " + deck.EndElevationMetres + " m");
            double angle = Math.Atan2(-(ramp.Control1.Z - ramp.Start.Z), ramp.Control1.X - ramp.Start.X) * 180 / Math.PI;
            Check(Math.Abs(angle - 15) <= RaisedShape.MaximumTurnDegrees, "the ramp leaves the deck near its mapped 15 degrees, not " + angle.ToString("0.0", CultureInfo.InvariantCulture));
            return 4;
        }

        /// <summary>
        /// Two unnamed one-way motorway decks (no name, no ref: SF's Central Freeway carriageways
        /// 222603227 / 222603229) 10 m apart, their outlines overlapping, over a street; a second street
        /// passes under the north deck only, which so needs more height there. Away from their ends the
        /// two decks stand at one height (within 0.3 m), and neither climbs past the clearance the
        /// streets need (no runaway like the 44 m of tying them in the solve).
        /// </summary>
        private static async Task<int> UnnamedDecksSideBySideGetOneHeight()
        {
            var deck = new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "2"), ("bridge", "yes"), ("layer", "1") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 5).Node(2, -450, 5).Node(3, 450, 5).Node(4, 900, 5)
                .Node(11, 900, -5).Node(12, 520, -5).Node(13, -520, -5).Node(14, -900, -5)
                .Node(21, 0, -400).Node(22, 0, 400)
                .Node(31, 150, 300).Node(32, 150, 1)
                .Way(10, new[] { ("highway", "motorway"), ("oneway", "yes") }, 1, 2)
                .Way(11, deck, 2, 3)
                .Way(12, new[] { ("highway", "motorway"), ("oneway", "yes") }, 3, 4)
                .Way(20, new[] { ("highway", "motorway"), ("oneway", "yes") }, 11, 12)
                .Way(21, deck, 12, 13)
                .Way(22, new[] { ("highway", "motorway"), ("oneway", "yes") }, 13, 14)
                .Way(30, "primary", 21, 22)
                .Way(40, "primary", 31, 32);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.BridgesSkipped == 0 && plan.Submissions.Any(s => s.SourceId == "osm:way:11" && s.Level > 0),
                "both decks are planned: " + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Reason)));
            RoadSubmission[] north = plan!.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray(), south = plan.Submissions.Where(s => s.SourceId == "osm:way:21").ToArray();
            Check(north.Length > 0 && south.Length > 0 && north.Concat(south).All(s => s.PrefabId.Contains("Oneway")), "the two decks remain separate");
            double HeightAt(RoadSubmission[] pieces, double x)
            {
                foreach (RoadSubmission s in pieces)
                {
                    double a = Math.Min(s.Start.X, s.End.X), b = Math.Max(s.Start.X, s.End.X);
                    if (x >= a && x <= b) return s.StartHeightMetres + (s.EndHeightMetres - s.StartHeightMetres) * (x - s.Start.X) / (s.End.X - s.Start.X);
                }
                return double.NaN;
            }
            double worst = 0, highest = 0;
            for (double x = -150; x <= 250; x += 10)
            {
                double n = HeightAt(north, x), s = HeightAt(south, x);
                worst = Math.Max(worst, Math.Abs(n - s));
                highest = Math.Max(highest, Math.Max(n, s));
            }
            Check(worst <= 0.3, "the decks stand at one height side by side, not " + worst.ToString("0.00", CultureInfo.InvariantCulture) + " m apart: north "
                + string.Join(" ", north.Select(s => s.StartHeightMetres.ToString("0.0", CultureInfo.InvariantCulture))) + ", south " + string.Join(" ", south.Select(s => s.StartHeightMetres.ToString("0.0", CultureInfo.InvariantCulture))));
            Check(highest <= Bridges.RoadClearanceMetres + 1, "neither deck climbs past what the streets need: " + highest.ToString("0.0", CultureInfo.InvariantCulture) + " m");
            return 3;
        }

        /// <summary>
        /// The owner's San Francisco run (2026-11-12, Road detail Everything): the Central Freeway / US 101
        /// interchange at 13th Street, South Van Ness Avenue and Mission Street, from the recording.
        /// Every join stands at one height; within 350 m (short of the Octavia Boulevard touchdown) no
        /// ramp or deck end is left open on the deck, and no motorway or ramp end is moved onto a
        /// merged junction. The unnamed elevated carriageways west of South Van Ness (222603227 /
        /// 222603229) are levelled to one height side by side where no other road meets them: at most
        /// 5 same-level elevated pairs there stand short of clearance (10 before ticket #78's second round).
        /// </summary>
        private static async Task<int> SanFranciscoCentralFreewayAt13thStreet()
        {
            TestPlace place = TestPlaces.SanFrancisco;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything
            };
            var timer = Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            timer.Stop();
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("San Francisco roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            var highway = new HashSet<string>(catalogue.Types.Where(t => t.Highway).Select(t => t.PrefabId), StringComparer.Ordinal);
            var centre = GoToTargets.ToMap(request, 37.7694, -122.4178);
            bool Inside(RoadPoint p) => Math.Abs(p.X - centre.X) < 350 && Math.Abs(p.Z - centre.Z) < 350;

            // Every join stands at one height.
            var ends = new Dictionary<string, List<(RoadSubmission Piece, double Elevation)>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach ((string id, double e) in new[] { (s.StartEndpoint, s.StartElevationMetres), (s.EndEndpoint, s.EndElevationMetres) })
                {
                    if (!ends.TryGetValue(id, out var list)) ends.Add(id, list = new List<(RoadSubmission, double)>());
                    list.Add((s, e));
                }
            var uneven = ends.Where(p => p.Value.Max(x => x.Elevation) - p.Value.Min(x => x.Elevation) > 0.05).ToArray();
            Check(uneven.Length == 0, uneven.Length + " joins have pieces at different heights, e.g. " + string.Join(", ", uneven.Take(3).Select(p => p.Key)));

            // No ramp or deck end left open on the deck at the interchange.
            var open = ends.Where(p => p.Value.Count == 1 && p.Value[0].Elevation >= 4 && highway.Contains(p.Value[0].Piece.PrefabId)
                && Inside(p.Value[0].Piece.StartEndpoint == p.Key ? p.Value[0].Piece.Start : p.Value[0].Piece.End)).ToArray();
            Check(open.Length == 0, open.Length + " ramp or deck ends are left open on the deck: " + string.Join(", ", open.Select(p => p.Value[0].Piece.Feature)));
            var warningSite = GoToTargets.ToMap(request, 37.7697, -122.4170);
            var missingLaneDirection = RoadLaneConnectivity.WithoutComplementaryDirection(plan.Submissions, catalogue)
                .Where(n => Math.Abs(n.Position.X - warningSite.X) <= 150 && Math.Abs(n.Position.Z - warningSite.Z) <= 125
                    && n.Roads.Any(r => r.Level > 0 && highway.Contains(r.PrefabId))).ToArray();
            Check(missingLaneDirection.Length == 0, "the Central Freeway deck near 13th Street has an arriving and a departing road at every one-way join: "
                + string.Join(", ", missingLaneDirection.Select(n => n.Endpoint)));
            int openRaised = ends.Count(p => p.Value.Count == 1 && Math.Abs(p.Value[0].Elevation) >= 4 && !p.Key.StartsWith("map-edge:", StringComparison.Ordinal));

            // The loop ramp between South Van Ness and the deck (8915677, 385184173, 27167746) comes down
            // from the deck to the ground with no piece steeper than the game's 20% (ticket #87).
            RoadSubmission[] loop = plan.Submissions.Where(s => s.SourceId == "osm:way:385184173" || s.SourceId == "osm:way:27167746" || s.SourceId == "osm:way:8915677").ToArray();
            double rise = loop.Length == 0 ? 0 : loop.Max(s => Math.Max(s.StartElevationMetres, s.EndElevationMetres)) - loop.Min(s => Math.Min(s.StartElevationMetres, s.EndElevationMetres));
            double steepest = loop.Select(s => Math.Abs(s.EndElevationMetres - s.StartElevationMetres) / Math.Max(1, Distance(s.Start, s.End))).DefaultIfEmpty(0).Max();
            Check(rise >= 7 && steepest <= Bridges.GameSteepestGrade + 0.01, "the loop ramp comes down from the deck to the ground within 20%, not " + rise.ToString("0.0", CultureInfo.InvariantCulture)
                + " m at up to " + (steepest * 100).ToString("0", CultureInfo.InvariantCulture) + "%: "
                + string.Join(", ", plan.Submissions.Where(s => s.SourceId == "osm:way:385184173" || s.SourceId == "osm:way:27167746" || s.SourceId == "osm:way:8915677")
                    .Select(s => s.SourceId.Substring(8) + " L" + s.Level + " " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + "->" + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture))));

            // Elevated carriageways side by side at different heights.
            int stacked = plan.ClearanceConflicts.Count(c => Inside(c.At) && c.Upper.Level == c.Lower.Level && highway.Contains(c.Upper.PrefabId) && highway.Contains(c.Lower.PrefabId));
            Check(stacked <= 5, stacked + " elevated carriageway pairs at the interchange stand short of clearance side by side");

            // No motorway or ramp end turned or moved onto a merged junction there.
            var features = new HashSet<string>(plan.Submissions.Where(s => highway.Contains(s.PrefabId) && (Inside(s.Start) || Inside(s.End))).Select(s => s.Feature), StringComparer.Ordinal);
            // (A ramp piece itself too short to build still merges its two junctions: never forced below the floor.)
            // (Turns away from a road beside it are kept: the game refuses overlapping raised surfaces.)
            string[] cleanup = { "onto a merged junction", "closer together than the game allows" };
            ReportEntry[] changed = report.Entries.Where(e => features.Contains(e.Feature) && cleanup.Any(c => e.Reason.Contains(c)) && !e.Reason.Contains("closer together than the game allows")).ToArray();
            int changedCity = report.Entries.Count(e => (e.Feature.Contains("(motorway") || e.Feature.Contains("(trunk_link)")) && (cleanup.Any(c => e.Reason.Contains(c)) || e.Reason.Contains(RaisedShape.TurnedReason)));
            Check(changed.Length == 0, changed.Length + " motorway or ramp roads at the interchange were moved onto a merged junction: " + string.Join("; ", changed.Select(e => e.Feature + ": " + e.Reason)));

            Console.WriteLine("San Francisco Everything: bridges " + plan.BridgesPlanned + " planned, " + plan.BridgesSkipped + " left out; tunnels " + plan.TunnelsPlanned + " planned, "
                + plan.TunnelsSkipped + " left out; " + openRaised + " raised or lowered ends open in the plan; " + changedCity + " motorway and ramp roads turned or moved by clean-up; "
                + plan.ClearanceConflicts.Count + " stacked pairs short of clearance (" + stacked + " between elevated carriageways at the interchange); interchange: " + features.Count + " motorway and ramp roads; planned in "
                + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            return 5;
        }

        /// <summary>
        /// Ticket #91: the game compares the outlines of two roads that share no node, not their centre
        /// lines, and refuses an elevated road whose surface stands less than 7 m over a road its outline
        /// runs over (a deck along a street below it, a ramp touching down beside a road). SF's US 101
        /// link 395566672 was refused over 13th Street 458779332, planned 7.1 m over it. Decks are raised
        /// where their joins can rise (only joins of raised pieces, only up, each join at one height), so
        /// at most <paramref name="most"/> elevated pairs remain short of the game's 7 m (before the raise,
        /// with this catalogue: SF 180, Monaco 30, Davis 0, Amsterdam MainRoads 58; after: 134, 23, 0, 52).
        /// </summary>
        internal static Task<int> CheckClearance(string place) => place switch
        {
            "davis" => DecksClearTheRoadsTheirOutlinesRunOver(TestPlaces.Davis, DetailLevel.Streets, 0),
            "amsterdam" => DecksClearTheRoadsTheirOutlinesRunOver(TestPlaces.Amsterdam, DetailLevel.MainRoads, 55),
            "monaco" => DecksClearTheRoadsTheirOutlinesRunOver(TestPlaces.Monaco, DetailLevel.Everything, 25),
            "san-francisco-flow" => SanFranciscoFreewayRampsReachTheirJoinsAndDecksClimbWithin20Percent(),
            _ => throw new ArgumentException("Expected davis, amsterdam, monaco or san-francisco-flow", nameof(place))
        };

        private static async Task<int> DecksClearTheRoadsTheirOutlinesRunOver(TestPlace place, DetailLevel detail, int most)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = detail,
                Log = Environment.GetEnvironmentVariable("WORLDENGINE_CLEARANCE_TRACE") == "1"
                    ? line => { if (line.StartsWith("Highway fallback", StringComparison.Ordinal)) Console.WriteLine(line); } : null
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(place.Name + " roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);

            // Every join at one height.
            var ends = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach ((string id, double h) in new[] { (s.StartEndpoint, s.StartElevationMetres), (s.EndEndpoint, s.EndElevationMetres) })
                {
                    if (!ends.TryGetValue(id, out var list)) ends.Add(id, list = new List<double>());
                    list.Add(h);
                }
            int uneven = ends.Count(p => p.Value.Max() - p.Value.Min() > 0.05);
            Check(uneven == 0, place.Name + ": " + uneven + " joins have pieces at different heights: " + string.Join("; ", ends.Where(p => p.Value.Max() - p.Value.Min() > 0.05).Take(3)
                .Select(p => p.Key + " " + string.Join("/", plan.Submissions.Where(s => s.StartEndpoint == p.Key || s.EndEndpoint == p.Key)
                    .Select(s => s.Feature + " L" + s.Level + " " + (s.StartEndpoint == p.Key ? s.StartElevationMetres : s.EndElevationMetres).ToString("0.00", CultureInfo.InvariantCulture))))));

            // Only raised roads are raised, and each says so.
            string marker = DeckClearance.Reason.Substring(0, DeckClearance.Reason.IndexOf('{'));
            var raisedFeatures = new HashSet<string>(report.Entries.Where(e => e.Reason.Contains(marker)).Select(e => e.Feature), StringComparer.Ordinal);
            int notRaisedPieces = plan.Submissions.Count(s => raisedFeatures.Contains(s.Feature) && s.Level <= 0 && !plan.Submissions.Any(o => o.Feature == s.Feature && o.Level > 0));
            Check(notRaisedPieces == 0, place.Name + ": " + notRaisedPieces + " ground or tunnel roads were raised for clearance");

            int shortPairs = plan.ClearanceConflicts.Count;
            Console.WriteLine(place.Name + " " + detail + " deck clearance: " + shortPairs + " elevated pairs short of clearance; " + raisedFeatures.Count + " roads raised for clearance");
            if (Environment.GetEnvironmentVariable("WORLDENGINE_CLEARANCE_TRACE") == "1")
            {
                Console.WriteLine(plan.HighwayScoreNote);
                foreach (RoadClearanceConflict c in plan.ClearanceConflicts)
                    Console.WriteLine(FormattableString.Invariant($"clearance\t{c.Upper.SourceId}\t{c.Lower.SourceId}\t{c.At}\t{c.GapMetres:F2}"));
            }
            Check(shortPairs <= most, place.Name + ": " + shortPairs + " elevated pairs stand short of the game's clearance (at most " + most + "): "
                + string.Join("; ", plan.ClearanceConflicts.Take(8).Select(c => c.Upper.Feature + " " + c.GapMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m over " + c.Lower.Feature)));
            // Most short pairs left are ramps leaving or joining a deck beside it and carriageways side by side
            // at different heights, raised together through their shared joins; SF's US 101 link 395566672
            // already comes down to 13th Street at 19%, so it cannot rise.
            if (place.Name == TestPlaces.SanFrancisco.Name) Check(raisedFeatures.Count >= 40, "San Francisco: only " + raisedFeatures.Count + " roads raised for clearance");
            if (place == TestPlaces.Monaco)
            {
                const string source = "osm:way:155081313";
                RoadSubmission[] tunnel = plan.Submissions.Where(s => s.SourceId == source).ToArray();
                Check(tunnel.Length > 0 && tunnel.All(s => s.Level < 0
                    && Math.Abs(s.EndHeightMetres - s.StartHeightMetres) <= Bridges.GameSteepestGrade * RoadsFinish.LengthOf(s) + 1e-6),
                    "La Provençale tunnel (155081313) is kept within the game's grade limit");
                var portals = tunnel.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(id => id)
                    .Where(g => g.Count() == 1).Select(g => g.Key).ToArray();
                Check(portals.Length == 2 && portals.All(id => plan.Submissions.Any(s => s.SourceId != source && (s.StartEndpoint == id || s.EndEndpoint == id))),
                    "La Provençale tunnel remains connected at both portals");
                ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road " + source + " ", StringComparison.Ordinal));
                Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains(Bridges.SteeperReason),
                    "La Provençale's steeper profile is reported: " + entry.Reason);
                return 7;
            }
            return 4;
        }

        /// <summary>
        /// Ticket #87 (SF's 13th Street / Mission touchdowns): a bridge over a primary road ends 100 m
        /// on at a junction of three ground streets, too close to come down at a street's 8% grade.
        /// The junction stays on the ground (every street there at ground height, none raised on a
        /// ramp) and the bridge comes down to it steeper, within the game's 20%, reported.
        /// </summary>
        private static async Task<int> ABridgeEndingAtAStreetJunctionComesDownToIt()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -600, 0).Node(2, -300, 0).Node(3, 100, 0)
                .Node(4, 100, 300).Node(5, 100, -300).Node(6, 400, 0)
                .Node(7, 0, -400).Node(8, 0, 400)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 2, 3)
                .Way(20, "secondary", 3, 4)
                .Way(21, "secondary", 3, 5)
                .Way(22, "secondary", 3, 6)
                .Way(30, "primary", 7, 8);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.BridgesSkipped == 0 && plan.Submissions.Any(s => s.SourceId == "osm:way:11" && s.Level > 0), "the bridge is planned: "
                + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Reason)));
            RoadPoint junction = osm.At(100, 0);
            var atJunction = plan!.Submissions.SelectMany(s => new[] { (s, s.StartElevationMetres, s.Start), (s, s.EndElevationMetres, s.End) })
                .Where(x => Distance(x.Item3, junction) < 0.01).ToArray();
            Check(atJunction.Length == 4 && atJunction.All(x => Math.Abs(x.Item2) < 0.05), "the junction stays on the ground: "
                + string.Join(", ", atJunction.Select(x => x.Item1.SourceId + " " + x.Item2.ToString("0.00", CultureInfo.InvariantCulture)))
                + " | " + string.Join("; ", plan.Submissions.Select(s => s.SourceId + " L" + s.Level + " " + s.Start + " " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + " -> " + s.End + " " + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture))));
            Check(!plan.Submissions.Any(s => s.SourceId.StartsWith("osm:way:2", StringComparison.Ordinal) && s.Level != 0), "no street at the junction is raised on a ramp");
            ReportEntry bridge = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:11 ", StringComparison.Ordinal));
            Check(bridge.Reason.Contains(Bridges.SteeperReason), "the steeper ramp is reported: " + bridge.Reason);
            return 4;
        }

        /// <summary>
        /// Ticket #87 (SF's Central Freeway / US 101 split east of South Van Ness, 222603227 and
        /// 25337748 leaving 119237653 at 7 degrees): a raised one-way motorway splits on the deck into
        /// two raised one-way motorways 10 degrees apart. Their road surfaces overlap for the first
        /// ~70 m; the game accepts that only between pieces sharing the split junction, so each branch's
        /// first piece reaches past the overlap (not the 30 m deck piece whose neighbour then overlaps
        /// the other branch), and keeps its mapped direction (no turn).
        /// </summary>
        private static async Task<int> DecksSplittingAtAShallowAngleGetFirstPiecesPastTheirOverlap()
        {
            double s5 = Math.Sin(5 * Math.PI / 180), c5 = Math.Cos(5 * Math.PI / 180);
            var deck = new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "2"), ("bridge", "yes"), ("layer", "1") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -500, 0).Node(3, 0, 0)
                .Node(4, 500 * c5, 500 * s5).Node(5, 900 * c5, 900 * s5)
                .Node(6, 500 * c5, -500 * s5).Node(7, 900 * c5, -900 * s5)
                .Node(8, -250, -300).Node(9, -250, 300).Node(10, 250, -300).Node(11, 250, 300)
                .Way(10, new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "2") }, 1, 2)
                .Way(11, deck, 2, 3)
                .Way(12, deck, 3, 4)
                .Way(13, new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "2") }, 4, 5)
                .Way(14, deck, 3, 6)
                .Way(15, new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "2") }, 6, 7)
                .Way(20, "primary", 8, 9)
                .Way(21, "primary", 10, 11);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.BridgesSkipped == 0, "the decks are planned");
            RoadPoint split = osm.At(0, 0);
            Check(plan!.Submissions.All(s => !s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)), "the branches remain separate from the split");
            foreach (string way in new[] { "osm:way:12", "osm:way:14" })
            {
                RoadSubmission first = plan.Submissions.Where(s => s.SourceId == way && !s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal))
                    .OrderBy(s => Distance(s.Start, split)).First();
                Check(Distance(first.Start, split) < 0.01 && Distance(first.End, split) >= 65,
                    way + "'s first deck piece reaches from the mapped split past the overlap with the other branch");
                ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road " + way + " ", StringComparison.Ordinal));
                Check(!entry.Reason.Contains(RaisedShape.TurnedReason), way + " keeps its mapped direction: " + entry.Reason);
            }
            return 4;
        }

        /// <summary>
        /// Ticket #87, over a whole recorded city at Everything: every node stands at one height for
        /// all pieces meeting there, and no raised or lowered piece ends in the air (more than 0.5 m
        /// off the ground) joining nothing away from the map edge: the game marks such an end, and a
        /// ramp ending at a dead-end street must come down to the ground there.
        /// </summary>
        private static async Task<int> NoRaisedEndJoinsNothing(TestPlace place, int allowedOpen)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Everything
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(place.Name + " roads were not planned");
            var ends = new Dictionary<string, List<(RoadSubmission Piece, double Elevation, RoadPoint At)>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach ((string id, double e, RoadPoint p) in new[] { (s.StartEndpoint, s.StartElevationMetres, s.Start), (s.EndEndpoint, s.EndElevationMetres, s.End) })
                {
                    if (!ends.TryGetValue(id, out var list)) ends.Add(id, list = new List<(RoadSubmission, double, RoadPoint)>());
                    list.Add((s, e, p));
                }
            double edge = place.MapSizeMetres / 2 - 30;
            var mixed = ends.Where(p => p.Value.Max(x => x.Elevation) - p.Value.Min(x => x.Elevation) > 0.05).ToArray();
            var open = ends.Where(p => p.Value.Count == 1 && Math.Abs(p.Value[0].Elevation) > 0.5
                && Math.Max(Math.Abs(p.Value[0].At.X), Math.Abs(p.Value[0].At.Z)) < edge).ToArray();
            Console.WriteLine(place.Name + " Everything: " + mixed.Length + " nodes with pieces at different heights, " + open.Length + " raised or lowered ends joining nothing: "
                + string.Join("; ", open.Take(40).Select(p => p.Value[0].Piece.Feature + " " + p.Value[0].Elevation.ToString("0.0", CultureInfo.InvariantCulture) + " m at "
                    + p.Value[0].At.X.ToString("0", CultureInfo.InvariantCulture) + "," + p.Value[0].At.Z.ToString("0", CultureInfo.InvariantCulture))));
            Check(mixed.Length == 0, place.Name + ": " + mixed.Length + " nodes have pieces at different heights, e.g. " + string.Join(", ", mixed.Take(3).Select(p => p.Key)));
            Check(open.Length <= allowedOpen, place.Name + ": " + open.Length + " raised or lowered ends join nothing (at most " + allowedOpen + ")");
            return 2;
        }

        /// <summary>
        /// Ticket #110 (the owner, 2026-11-14, SF freeway screenshots 25-28), over the San Francisco recording at
        /// Everything: the ramp from US 101 onto I 80 (765856754) reaches the I 80 node instead of stopping
        /// in the air 10 m short (its last piece was too short and was left out); one-way highway
        /// pieces left with their flow ending (no piece going on, or none coming in) are few; and no
        /// raised highway piece climbs steeper than the game's 20% in one piece. Before: 12 one-way
        /// highway flow dead ends and 14 raised highway pieces over 20%.
        /// </summary>
        private static async Task<int> SanFranciscoFreewayRampsReachTheirJoinsAndDecksClimbWithin20Percent()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.SanFrancisco);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(TestPlaces.SanFrancisco.Latitude, TestPlaces.SanFrancisco.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, TestPlaces.SanFrancisco.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything,
                Log = Environment.GetEnvironmentVariable("WORLDENGINE_CLEARANCE_TRACE") == "1"
                    ? line => { if (line.StartsWith("Highway fallback", StringComparison.Ordinal)) Console.WriteLine(line); } : null
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("San Francisco roads were not planned");
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            bool Highway(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) && t.Highway;
            bool OneWay(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) && t.OneWay;

            var continuations = RoadsRetry.DirectedContinuations(plan);
            Check(plan.Submissions.Any(s => s.SourceId == "osm:way:84733260" && s.RetryParts.Count > 1 && continuations.Contains(s)),
                "the one-way continuation of SF way 84733260 is retried whole before it can be broken into fallback parts");
            Check(!RoadLaneConnectivity.WithoutComplementaryDirection(plan.Submissions, catalogue)
                .Any(n => n.Roads.Any(s => s.SourceId == "osm:way:84788981")),
                "Muir Loop 84788981 keeps the tight turn that connects its two one-way arms");

            RoadSubmission[] ramp = plan.Submissions.Where(s => s.SourceId == "osm:way:765856754").ToArray();
            Check(ramp.Any(s => s.EndEndpoint == "osm:node:308712276:family:road" && plan.Submissions.Any(o => o.SourceId != s.SourceId && (o.StartEndpoint == s.EndEndpoint || o.EndEndpoint == s.EndEndpoint))),
                "the US 101 ramp onto I 80 (765856754) reaches the I 80 node 308712276: " + string.Join("; ", ramp.Select(s => s.StartEndpoint + " -> " + s.EndEndpoint)));

            // Exit 434A: a cut of the same source piece in successive rounds once reused the
            // first cut's ID, creating a junction between separate points on the ramp.
            RoadSubmission[] exit434A = plan.Submissions.Where(s => s.SourceId == "osm:way:25337748").ToArray();
            var cuts = exit434A
                .SelectMany(s => new[] { (Id: s.StartEndpoint, At: s.Start, Out: true), (Id: s.EndEndpoint, At: s.End, Out: false) })
                .Where(e => e.Id.StartsWith("raised-cut:", StringComparison.Ordinal)).GroupBy(e => e.Id).ToArray();
            var crossed = cuts.Where(g => g.Count(e => e.Out) != 1 || g.Count(e => !e.Out) != 1).ToArray();
            Check(cuts.Length > 0 && crossed.Length == 0, "US 101 ramp 25337748 has one arrival and one departure at each cut: "
                + string.Join("; ", crossed.Select(g => g.Key + " " + string.Join(", ", g.Select(e => e.At)))));
            var dataset = plan.SourceDataset!;
            var mappedRamp = dataset.Ways.Single(w => w.OsmWayId == 25337748).OrderedNodeIds;
            var mappedStart = plan.SourceContext!.RealToCS2(dataset.GetNode(mappedRamp[0]).Coordinate);
            var mappedEnd = plan.SourceContext.RealToCS2(dataset.GetNode(mappedRamp[mappedRamp.Count - 1]).Coordinate);
            Check(exit434A.All(OneWay)
                && exit434A.Any(s => Distance(s.Start, new RoadPoint(mappedStart.X, mappedStart.Z)) <= 10)
                && exit434A.Any(s => Distance(s.End, new RoadPoint(mappedEnd.X, mappedEnd.Z)) <= 10),
                "US 101 ramp 25337748 stays one-way and reaches both mapped ends within 10 m");

            // One-way flow: at a node, a one-way highway piece arriving needs a piece leaving (and the other way), away from the map edge.
            var arriving = new Dictionary<string, int>(StringComparer.Ordinal);
            var leaving = new Dictionary<string, int>(StringComparer.Ordinal);
            var points = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
            {
                bool oneWay = OneWay(s);
                arriving[s.EndEndpoint] = (arriving.TryGetValue(s.EndEndpoint, out int a) ? a : 0) + 1;
                leaving[s.StartEndpoint] = (leaving.TryGetValue(s.StartEndpoint, out int l) ? l : 0) + 1;
                if (!oneWay) { arriving[s.StartEndpoint] = (arriving.TryGetValue(s.StartEndpoint, out a) ? a : 0) + 1; leaving[s.EndEndpoint] = (leaving.TryGetValue(s.EndEndpoint, out l) ? l : 0) + 1; }
                points[s.StartEndpoint] = s.Start; points[s.EndEndpoint] = s.End;
            }
            double edge = TestPlaces.SanFrancisco.MapSizeMetres / 2 - 30;
            bool Inside(string id) => Math.Max(Math.Abs(points[id].X), Math.Abs(points[id].Z)) < edge;
            var dead = plan.Submissions.Where(s => Highway(s) && OneWay(s)
                && ((Inside(s.EndEndpoint) && !leaving.ContainsKey(s.EndEndpoint)) || (Inside(s.StartEndpoint) && !arriving.ContainsKey(s.StartEndpoint)))).ToArray();
            int steep = plan.Submissions.Count(s => s.Level > 0 && Highway(s) && ShapeModel.LengthOf(s) > 1
                && Math.Abs(s.EndHeightMetres - s.StartHeightMetres) / ShapeModel.LengthOf(s) > Bridges.GameSteepestGrade + 0.005);
            Console.WriteLine("San Francisco Everything: " + dead.Length + " one-way highway pieces whose flow ends (" + string.Join("; ", dead.Take(12).Select(s => s.Feature)) + "), "
                + steep + " raised highway pieces steeper than 20%");
            if (Environment.GetEnvironmentVariable("WORLDENGINE_CLEARANCE_TRACE") == "1")
            {
                Console.WriteLine(plan.HighwayScoreNote);
                var notes = result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.ToLookup(e => e.Feature, StringComparer.Ordinal);
                foreach (RoadSubmission s in dead)
                    foreach (var id in new[] { s.StartEndpoint, s.EndEndpoint }.Where(id => Inside(id) && (!arriving.ContainsKey(id) || !leaving.ContainsKey(id))))
                    {
                        var sources = plan.SourceGraph!.Edges.Where(e => e.FromNodeId == id || e.ToNodeId == id).Select(e => "osm:way:" + e.SourceWayId).Distinct();
                        Console.WriteLine($"flow\t{s.SourceId}\t{id}\t{points[id]}\t{string.Join(",", sources)}\t{string.Join(" | ", notes[s.Feature].Select(n => n.Reason))}");
                    }
            }
            Check(dead.Length <= 10, dead.Length + " one-way highway pieces end their flow away from the map edge (at most 10; 12 before ticket #110)");
            Check(steep <= 4, steep + " raised highway pieces climb steeper than the game's 20% in one piece (at most 4; 14 before ticket #110)");
            return 7;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Interchanges check failed: " + what);
        }
    }
}
