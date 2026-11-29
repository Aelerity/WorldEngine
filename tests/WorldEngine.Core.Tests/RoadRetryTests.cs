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
    /// A refused road piece costs a short stretch, not the whole piece (ticket #64b), through the
    /// plan seam and the report: every piece long enough carries the parts the Mod hands to the game
    /// once more if the game refuses it; the report accounts for refused parts exactly; road ends
    /// left open by refusals are counted; no piece runs over planned water.
    /// </summary>
    internal static class RoadRetryTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await ALongPieceCarriesShortRetryPartsAlongItsCurve();
            checks += await AShortPieceIsRetriedWhole();
            checks += await ARefusedPartLeavesTheRoadApproximated();
            checks += await AllPartsRefusedSkipsTheRoad();
            checks += await RoadEndsLeftOpenAreCounted();
            checks += await APartlyBuiltRoadIsStillNamed();
            checks += await RetryPartsAndWater(TestPlaces.Davis, DetailLevel.Streets, false);
            checks += await RetryPartsAndWater(TestPlaces.Amsterdam, DetailLevel.MainRoads, true);
            Console.WriteLine("Road retry tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<(RoadsPlan Plan, LayerReport Report, RoadSubmission Piece)> StraightRoad(double length)
        {
            // Way 10 runs straight between two junctions (ways 20 and 30 cross it at its ends).
            var osm = new RoadsCleanupTests.SyntheticOsm();
            osm.Node(1, 0, 0).Node(2, length, 0).Node(3, 0, 100).Node(4, 0, -100).Node(5, length, 100).Node(6, length, -100);
            osm.Way(10, "primary", 1, 2).Way(20, "primary", 3, 1, 4).Way(30, "primary", 5, 2, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            return (plan!, report, plan!.Submissions.Single(s => s.SourceId == "osm:way:10"));
        }

        private static async Task<int> ALongPieceCarriesShortRetryPartsAlongItsCurve()
        {
            (RoadsPlan _, LayerReport _, RoadSubmission piece) = await StraightRoad(180);
            IReadOnlyList<RoadSubmission> parts = piece.RetryParts;
            Check(parts.Count >= 3, "a 180 m piece is cut into at least 3 retry parts, not " + parts.Count);
            Check(RoadsRetry.TryWholeFirst(piece, "motorway") && RoadsRetry.TryWholeFirst(piece, "motorway_link")
                && !RoadsRetry.TryWholeFirst(piece, "primary"), "only a whole highway piece goes ahead of its split retries");
            Check(parts[0].StartEndpoint == piece.StartEndpoint && Same(parts[0].Start, piece.Start), "the first part starts where the piece starts");
            Check(parts[parts.Count - 1].EndEndpoint == piece.EndEndpoint && Same(parts[parts.Count - 1].End, piece.End), "the last part ends where the piece ends");
            for (int i = 0; i + 1 < parts.Count; i++)
                Check(parts[i].EndEndpoint == parts[i + 1].StartEndpoint && Same(parts[i].End, parts[i + 1].Start),
                    "parts " + i + " and " + (i + 1) + " meet at one endpoint with the same position");
            Check(parts.Select(p => p.EndEndpoint).Take(parts.Count - 1).Distinct(StringComparer.Ordinal).Count() == parts.Count - 1, "each inner joint has its own endpoint identity");
            foreach (RoadSubmission p in parts)
            {
                Check(p.RetryOf == piece && p.Planned == piece && p.RetryParts.Count == 0, "a part knows its piece and has no parts of its own");
                Check(p.Feature == piece.Feature && p.SourceId == piece.SourceId && p.PrefabId == piece.PrefabId && p.Name == piece.Name, "a part is the same road and road type");
                for (int k = 0; k <= 8; k++)
                    Check(RoadPiecesTests.DistanceToCurve(piece, RoadPiecesTests.At(p, k / 8d)) < 0.01, "a part lies on the piece's curve");
                double length = RoadsCleanupTests.Distance(p.Start, p.End);
                Check(length <= 70, "a part is at most 70 m long (" + length.ToString("0.0", CultureInfo.InvariantCulture) + " m)");
                Check(length >= 2 * (12 + 0.16), "a part is long enough for the game between two connected ends (" + length.ToString("0.0", CultureInfo.InvariantCulture) + " m)");
            }
            return 8;
        }

        private static async Task<int> AShortPieceIsRetriedWhole()
        {
            (RoadsPlan _, LayerReport _, RoadSubmission piece) = await StraightRoad(45);
            Check(piece.RetryParts.Count == 0, "a 45 m Medium Road piece is too short to cut and has no retry parts (" + piece.RetryParts.Count + ")");
            Check(piece.Planned == piece && piece.RetryOf == null, "a planned piece stands for itself");
            return 2;
        }

        // Through the plan seam: Main Street (way 1) runs 150 m from a dead end (node 1) to a junction
        // with way 5 (node 2), then 60 m on to node 3, where way 2 carries on for 60 m. So Main Street
        // has two pieces, a (150 m, cut into retry parts) and b (60 m, too short to cut), and c is way 2.
        internal static async Task<(RoadsPlan Plan, LayerReport Report, RoadSubmission A, RoadSubmission B, RoadSubmission C)> Planned()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm();
            osm.Node(1, 0, 0).Node(2, 150, 0).Node(3, 210, 0).Node(4, 270, 0).Node(5, 150, 100).Node(6, 150, -100);
            osm.Way(1, new[] { ("highway", "primary"), ("name", "Main Street") }, 1, 2, 3).Way(5, "primary", 5, 2, 6).Way(2, "primary", 3, 4);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            RoadSubmission[] main = plan!.Submissions.Where(s => s.SourceId == "osm:way:1").OrderBy(s => Math.Min(s.Start.X, s.End.X)).ToArray();
            Check(main.Length == 2 && main[0].RetryParts.Count == 3 && main[1].RetryParts.Count == 0, "Main Street is a 150 m piece with three retry parts and a 60 m piece with none ("
                + string.Join(", ", main.Select(m => m.RetryParts.Count)) + ")");
            return (plan, report, main[0], main[1], plan.Submissions.Single(s => s.SourceId == "osm:way:2"));
        }

        // The parts of a in order from the dead end (node 1) towards the junction.
        private static RoadSubmission[] PartsFromDeadEnd(RoadSubmission a) =>
            a.Start.X < a.End.X ? a.RetryParts.ToArray() : a.RetryParts.Reverse().ToArray();

        private static async Task<int> ARefusedPartLeavesTheRoadApproximated()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission a, RoadSubmission _, RoadSubmission _) = await Planned();
            ImportReport applied = new ImportReport(new[] { planned })
                .WithRoadsRefused(plan, new[] { new RoadRefusal(a.RetryParts[1], "the game refused it: invalid shape") });
            ReportEntry entry = applied.Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature == a.Feature);
            Check(entry.Outcome == Outcome.Approximated, "a road with one refused part is approximated, not " + entry.Outcome);
            Check(entry.Reason.Contains("1 of its 2 pieces was built in part (1 of 3 stretches not built)") && entry.Reason.Contains("invalid shape"),
                "the reason names the refused stretch and the game's reason: " + entry.Reason);
            var diagnosis = new RoadWarningPlan(plan, new[] { new RoadRefusal(a.RetryParts[1], "invalid shape") });
            Check(diagnosis.Cause(new[] { a.PieceId }, a.RetryParts[1].Start, false, false, 0, 0, 0, false, 14336)
                == "a continuing stretch was refused", "a warning beside a refused retry stretch names the gap");
            Check(diagnosis.Cause(new[] { a.PieceId }, a.RetryParts[1].Start, false, false, 1, 0, 0, false, 14336)
                == "the generated road lane has no connection", "a compatible built arm leaves a lane-level question");
            Check(diagnosis.Cause(new[] { a.PieceId }, a.RetryParts[1].Start, false, false, 1, 0, 0, false, 14336, ownerLaneEnds: 2)
                == "the continuing arm has fewer compatible lanes", "a two-to-one lane transition is reported with the observed lane mismatch");
            return 5;
        }

        private static async Task<int> AllPartsRefusedSkipsTheRoad()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission a, RoadSubmission b, RoadSubmission _) = await Planned();
            var refusals = a.RetryParts.Select(p => new RoadRefusal(p, "the game refused it: in water")).Append(new RoadRefusal(b, "the game refused it: invalid shape"));
            ReportEntry entry = new ImportReport(new[] { planned }).WithRoadsRefused(plan, refusals)
                .Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature == a.Feature);
            Check(entry.Outcome == Outcome.Skipped, "a road whose every piece and part was refused is skipped, not " + entry.Outcome);
            Check(entry.Reason.Contains("in water") && entry.Reason.Contains("invalid shape"), "with the game's reasons: " + entry.Reason);

            ReportEntry partly = new ImportReport(new[] { planned }).WithRoadsRefused(plan, a.RetryParts.Select(p => new RoadRefusal(p, "the game refused it: in water")))
                .Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature == a.Feature);
            Check(partly.Outcome == Outcome.Approximated && partly.Reason.StartsWith("1 of its 2 pieces were not built", StringComparison.Ordinal),
                "a piece whose every part was refused counts as one piece not built: " + partly.Reason);
            return 3;
        }

        private static async Task<int> RoadEndsLeftOpenAreCounted()
        {
            (RoadsPlan plan, LayerReport planned, RoadSubmission a, RoadSubmission b, RoadSubmission _) = await Planned();
            RoadSubmission[] parts = PartsFromDeadEnd(a);
            LayerReport none = new ImportReport(new[] { planned }).WithRoadsRefused(plan, Array.Empty<RoadRefusal>()).Layers.Single(l => l.Layer == Layer.Roads);
            Check(RoadsReport.OpenEnds(plan, Array.Empty<RoadRefusal>()) == 0, "nothing refused leaves no road end open");
            // b ends at node 2, where way 5 still meets a (no open end), and at node 3, where c now ends alone.
            Check(RoadsReport.OpenEnds(plan, new[] { new RoadRefusal(b, "the game refused it: invalid shape") }) == 1, "refusing b leaves c's end at node 3 open");
            Check(RoadsReport.OpenEnds(plan, new[] { new RoadRefusal(parts[1], "x") }) == 2, "a refused middle part leaves two road ends open");
            Check(RoadsReport.OpenEnds(plan, new[] { new RoadRefusal(parts[0], "x") }) == 1, "a refused part at a dead end leaves one road end open");
            LayerReport roads = new ImportReport(new[] { planned }).WithRoadsRefused(plan, new[] { new RoadRefusal(parts[1], "the game refused it: invalid shape") }).Layers.Single(l => l.Layer == Layer.Roads);
            Check(roads.Notes.Any(n => n.Contains("2 road ends")), "the Roads Layer report says how many road ends were left open: " + string.Join(" | ", roads.Notes));
            Check(new ImportReport(new[] { roads }).ToText().Contains("2 road ends") && new ImportReport(new[] { roads }).ToJson().Contains("\"notes\":["), "the note is in the text and the JSON report");
            // (The planned report already names the road source in a note of its own.)
            Check(none.Notes.SequenceEqual(planned.Notes) && !none.Notes.Any(n => n.Contains("road ends")), "no open-ends note when nothing was refused");
            return 7;
        }

        private static async Task<int> APartlyBuiltRoadIsStillNamed()
        {
            (RoadsPlan plan, LayerReport _, RoadSubmission a, RoadSubmission b, RoadSubmission _) = await Planned();
            string feature = "name \"Main Street\" on road osm:way:1";
            var names = new LayerReport(Layer.RoadNames, new[] { new ReportEntry(Outcome.Built, feature, string.Empty) });
            var street = new GameStreet(new[] { new StreetPiece(a, 100), new StreetPiece(b, 60) });
            ImportReport named = new ImportReport(new[] { names }).WithRoadNames(plan, new[] { street }, null, new[] { new RoadRefusal(a.RetryParts[2], "x") });
            ReportEntry entry = named.Layers.Single().Entries.Single();
            Check(entry.Outcome == Outcome.Built, "a road with one refused part that carries its name is named (" + entry.Outcome + " " + entry.Reason + ")");
            ImportReport gone = new ImportReport(new[] { names }).WithRoadNames(plan, Array.Empty<GameStreet>(), null,
                a.RetryParts.Select(p => new RoadRefusal(p, "x")).Append(new RoadRefusal(b, "x")));
            Check(gone.Layers.Single().Entries.Single().Reason.Contains("refused"), "a road with every part refused is not named because it was refused: " + gone.Layers.Single().Entries.Single().Reason);
            return 2;
        }

        /// <summary>
        /// A recorded place with terrain, water and roads: every long piece has short retry parts, no
        /// ground-level piece runs over planned water for more than a few metres (a road clipping a 7 m water cell
        /// along a shore is kept), and every road that lost a stretch to water says so.
        /// </summary>
        private static async Task<int> RetryPartsAndWater(TestPlace place, DetailLevel detail, bool expectWaterCuts)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return PlaceSuites.Skip(TestPlaces.SuiteName(place), place, "terrain, water and road recording");
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place))
            { RoadCatalogue = RoadsLayerTests.FixtureCatalogue(), DetailLevel = detail };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads!;
            WaterPlan water = result.Plan.Water!;
            int withParts = 0, longPieces = 0;
            foreach (RoadSubmission s in plan.Submissions)
            {
                double length = RoadsCleanupTests.Distance(s.Start, s.End);
                if (length > 120) { longPieces++; Check(s.RetryParts.Count >= 2, "a " + length.ToString("0", CultureInfo.InvariantCulture) + " m piece has retry parts: " + s); }
                if (s.RetryParts.Count > 0) withParts++;
                foreach (RoadSubmission p in s.RetryParts)
                    Check(RoadsCleanupTests.Distance(p.Start, p.End) <= 75, "retry parts are short: " + p);
                // Sampled every metre or so: no wet run longer than 20 m. Bridges and their ramps pass
                // over the water (#55; BridgesTests checks their clearance) and tunnels and their
                // portal ramps under it (#56; TunnelsTests checks their depth), so they are not cut.
                if (s.Level != 0) continue;
                int samples = Math.Max(8, (int)Math.Ceiling(length)), run = 0;
                for (int k = 0; k <= samples; k++)
                {
                    RoadPoint q = RoadPiecesTests.At(s, k / (double)samples);
                    run = water.IsWaterAt(q.X, q.Z) ? run + 1 : 0;
                    Check(run * length / samples <= 20, "no planned piece runs over planned water for more than 20 m: " + s);
                }
            }
            Check(longPieces > 0 && withParts >= longPieces, "long pieces have retry parts (" + withParts + " pieces with parts, " + longPieces + " over 120 m)");
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            ReportEntry[] cut = roads.Entries.Where(e => e.Reason.Contains(RoadsWaterReason)).ToArray();
            Check(expectWaterCuts ? cut.Length > 0 : cut.Length == 0, place.Name + ": " + cut.Length + " roads report a stretch over water left out");
            var planned = new HashSet<string>(plan.Submissions.Select(s => s.Feature), StringComparer.Ordinal);
            foreach (ReportEntry e in cut)
                Check(e.Outcome == Outcome.Skipped ? !planned.Contains(e.Feature) : e.Outcome == Outcome.Approximated && planned.Contains(e.Feature),
                    "a road wholly over water is skipped and has no piece; one cut at the water keeps its dry pieces: " + e.Outcome + " " + e.Feature);
            Console.WriteLine(place.Name + " " + detail + ": " + plan.Submissions.Count + " submissions, " + withParts + " with retry parts ("
                + plan.Submissions.Sum(s => s.RetryParts.Count) + " parts); " + cut.Length + " roads cut at water");
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 4);
        }

        // Changed deliberately by #55: bridges are planned now, so the reason no longer defers them to a later milestone.
        private const string RoadsWaterReason = "crosses water and is not marked as a bridge";
        private static bool Same(RoadPoint a, RoadPoint b) => a.X == b.X && a.Z == b.Z;

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
