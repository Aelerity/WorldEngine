using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    internal static class RoadCensusTests
    {
        public static int Run()
        {
            int checks = 0;
            RoadType Type(string id, double width, double offset = 0.5) =>
                new RoadType(id, width, 1, 1, false, false, true, false, null, null, null, null, 0, nodeOffsetMeters: offset);
            var wide = Type("Wide", 12);
            var narrow = Type("Narrow", 10);
            var tiny = Type("Tiny", 8);
            var shortOffset = Type("Short offset", 12, 0.25);
            var catalogue = new RoadCatalogue("census", new[] { wide, narrow, tiny, shortOffset });
            var piece = new RoadSubmission("road", "osm:way:1", "piece", "Wide", "a", "b",
                new RoadPoint(0, 0), new RoadPoint(36, 5), new RoadPoint(74, 5), new RoadPoint(110, 0));
            piece.RetryParts = new[] { RoadsFinish.Segment(piece, 0, 0.5, "a", "old", null) };
            var a = FoldRepairTests.S("a", "a", wide.PrefabId, "a", "outer-a", 0, 0, 0, 60);
            var b = FoldRepairTests.S("b", "b", wide.PrefabId, "b", "outer-b", 110, 0, 110, -60);
            var far = FoldRepairTests.S("far", "far", tiny.PrefabId, "far:a", "far:b", 200, 0, 250, 0);
            var plan = new RoadsPlan(new[] { piece, a, b, far });
            plan.AlternativePlanner = new RoadAlternativePlanner(plan, catalogue, s => catalogue.Types, _ => false, null, 1000);
            var requests = new[] { new RoadCensusRequest(piece, false, null), new RoadCensusRequest(far, false, null) };
            var candidates = plan.CensusCandidates(requests, new[] { a, b }).Where(c => c.Original == piece).ToArray();

            Check(candidates.Length > 5 && candidates.Length <= RoadCensusCandidate.Limit + 1, "census covers the wider list within its cap");
            Check(candidates.Count(c => c.Kind == "original") == 1 && candidates[0].Parts.Single() == piece, "the original has one solo replay");
            foreach (string kind in new[] { "narrower", "narrowest", "shorter node offset", "narrower and eased", "eased both ends", "split" })
                Check(candidates.Any(c => c.Kind == kind), "census lists " + kind);
            foreach (double move in new[] { 1d, 2d, 3d })
                Check(candidates.Any(c => c.Kind == "eased one end" && Math.Abs(c.HandleMoveMetres - move) < 1e-6), "census lists a " + move + " m single-end move");
            Check(candidates.All(c => c.Parts[0].StartEndpoint == "a" && c.Parts.Last().EndEndpoint == "b"), "directed external joins stay fixed");
            Check(candidates.Where(c => c.Kind == "split").All(c => c.Parts.Count == 2 && c.Parts[0].End.Equals(c.Parts[1].Start)
                && c.Parts[0].EndEndpoint == c.Parts[1].StartEndpoint), "every changed split has two matching parts");
            var signatures = candidates.Select(c => string.Join("|", c.Parts.Select(p => (p.PrefabId, p.Start, p.Control1, p.Control2, p.End).ToString())));
            Check(signatures.Distinct().Count() == candidates.Length, "duplicate courses have only one verdict");
            var rounds = plan.AlternativesFor(new[] { piece });
            for (var round = rounds.Next(); round.Count != 0; round = rounds.Next())
                foreach (RoadAlternative alternative in round)
                    Check(candidates.Any(c => c.Parts.Count == 1 && c.Parts[0].PrefabId == alternative.Course.PrefabId
                        && c.Parts[0].Control1.Equals(alternative.Course.Control1) && c.Parts[0].Control2.Equals(alternative.Course.Control2)),
                        "every regular alternative also appears in the census");

            var close = FoldRepairTests.S("close", "close", wide.PrefabId, "a", "outer-close", 0, 0, 60, 15);
            var pairs = plan.CensusJunctionCandidates(piece, close, "a").ToArray();
            var narrowPair = pairs.Single(c => c.Kind == "both arms narrower");
            Check(narrowPair.Parts.Single().PrefabId == narrow.PrefabId && narrowPair.NeighbourReplacement!.PrefabId == narrow.PrefabId,
                "the width candidate narrows both arms");
            var easedPair = pairs.Single(c => c.Kind == "eased neighbour handle");
            Check(easedPair.Parts.Single().Control1.Equals(piece.Control1) && easedPair.NeighbourReplacement!.Control2.Equals(close.Control2)
                && !easedPair.NeighbourReplacement.Control1.Equals(close.Control1) && easedPair.HandleMoveMetres <= 3,
                "the handle candidate changes only the neighbour's handle at the junction");
            Check(pairs.All(c => c.NeighbourReplacement!.StartEndpoint == "a" && c.NeighbourReplacement.EndEndpoint == "outer-close")
                && !plan.CensusJunctionCandidates(piece, close, "b").Any(), "only preview both arms at a shared endpoint");

            var recovery = new RoadsPlan(new[] { piece, close, a, b });
            recovery.AlternativePlanner = new RoadAlternativePlanner(recovery, catalogue, _ => catalogue.Types, _ => false, null, 1000);
            RoadCensusCandidate repaired = recovery.GroundJunctionRecovery(piece, close, "a", new RoadPoint(0, 0))!;
            Check(repaired.Kind == "eased neighbour handle" && repaired.HandleMoveMetres <= 3
                && repaired.NeighbourReplacement!.Start.Equals(close.Start) && repaired.NeighbourReplacement.End.Equals(close.End)
                && repaired.NeighbourReplacement.PrefabId == close.PrefabId, "acute recovery keeps both joins and both road types");
            Check(repaired.AcceptedRecovery(close).Select(c => c.Original).SequenceEqual(new[] { piece, close }),
                "both source roads get a reason when a paired alternative is applied");
            Check(recovery.GroundJunctionRecovery(piece, close, "a", new RoadPoint(30, 0)) == null
                && recovery.GroundJunctionRecovery(piece, a, "a", new RoadPoint(0, 0)) == null,
                "wide angles and errors away from the shared end do not change an existing arm");
            var junctionChoices = recovery.GroundRecoveryCandidates(new[] { new RoadCensusRequest(piece, false, new RoadPoint(0, 0)) },
                new[] { close, a, b }, recovery.ServiceStubsForRecovery());
            Check(junctionChoices.First().Kind == "original" && junctionChoices.All(c => c.Parts[0].PrefabId == piece.PrefabId)
                && junctionChoices.Count(c => c.Kind == "eased one end" && !c.Parts[0].Control1.Equals(piece.Control1)) > 1,
                "acute recovery can try several bounded moves at the same end without changing the road type");

            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -120, 0).Node(2, 0, 0).Node(3, 120, 0).Node(4, 0, 25)
                .Node(5, 0, -25).Node(6, -120, -90).Node(7, 120, -90)
                .Node(8, 120, -65).Node(9, 30, -45).Node(10, -120, -65).Node(11, -120, 40)
                .Way(101, "residential", 1, 2, 3).Way(102, "residential", 6, 7)
                .Way(103, new[] { ("highway", "service"), ("service", "driveway") }, 2, 4)
                .Way(104, new[] { ("highway", "service"), ("service", "parking_aisle") }, 2, 5)
                .Way(105, "footway", 5, 9)
                .Way(106, "service", 7, 8)
                .Way(107, new[] { ("highway", "service"), ("name", "Named Access") }, 6, 10)
                .Way(108, "service", 1, 11);
            ImportResult serviceImport = osm.PlanLayersAsync(DetailLevel.Everything, Layer.Roads).GetAwaiter().GetResult();
            RoadsPlan servicePlan = serviceImport.Plan.Roads!;
            LayerReport serviceReport = serviceImport.Report.Layers.Single();
            var stubs = servicePlan.ServiceStubsForRecovery();
            Check(stubs.Count == 2 && stubs.Keys.Select(s => s.SourceId).ToHashSet().SetEquals(new[] { "osm:way:103", "osm:way:106" }),
                "short unnamed leaves can attach to one road, but a path join, name or long way disqualifies them; got "
                + string.Join(", ", stubs.Keys.Select(s => s.SourceId)) + " from "
                + string.Join(", ", servicePlan.Submissions.Select(s => $"{s.SourceId} {s.StartEndpoint} -> {s.EndEndpoint} {s.PredictedRefusal}")));
            Check(RoadsPlan.CanOmitRefusedServiceStub("InvalidShape, OverlapExisting") && !RoadsPlan.CanOmitRefusedServiceStub("InvalidShape, InWater")
                && RoadsPlan.CanOmitRefusedServiceStub("OverlapExisting, ShortDistance") && !RoadsPlan.CanOmitRefusedServiceStub("ShortDistance")
                && !RoadsPlan.CanOmitRefusedServiceStub("no generated road"), "omission needs shape or overlap, possibly with short distance");
            RoadSubmission stub = stubs.Keys.Single(p => p.SourceId == "osm:way:103");
            Check(servicePlan.GroundRecoveryCandidates(Array.Empty<RoadCensusRequest>(), Array.Empty<RoadSubmission>(), stubs).Count == 0,
                "eligible leaves have no effect on the plan before a refusal");
            var omission = new RoadRefusal(stub, "short driveway refused in every shape");
            LayerReport applied = new ImportReport(new[] { serviceReport }).WithRoadsRefused(servicePlan, new[] { omission }).Layers.Single();
            Check(applied.Entries.Single(e => e.Feature == stub.Feature).Outcome == Outcome.Skipped
                && applied.Entries.Where(e => e.Feature != stub.Feature).SequenceEqual(serviceReport.Entries.Where(e => e.Feature != stub.Feature)),
                "a refused leaf is skipped with its reason and the through roads keep their outcomes");

            var left = RoadsFinish.Segment(stub, 0, 0.5, stub.StartEndpoint, "stub-mid", pieceId: "stub-left");
            var right = RoadsFinish.Segment(stub, 0.5, 1, "stub-mid", stub.EndEndpoint, pieceId: "stub-right");
            servicePlan.Submissions = servicePlan.Submissions.Where(p => p != stub).Concat(new[] { left, right }).ToArray();
            var splitStub = servicePlan.ServiceStubsForRecovery()[left];
            Check(splitStub.Pieces.SequenceEqual(new[] { left, right }) && splitStub.Junction == stubs[stub].Junction,
                "a two-piece leaf keeps its external junction and is eligible as one way");
            var pending = new HashSet<RoadSubmission> { left, right };
            var confirmed = new HashSet<RoadSubmission> { left };
            var blocked = new HashSet<RoadSubmission>();
            Check(!splitStub.AllPiecesRefused(pending, confirmed, blocked), "one refused piece cannot remove a two-piece way");
            confirmed.Add(right);
            Check(splitStub.AllPiecesRefused(pending, confirmed, blocked), "both confirmed refusals allow the whole leaf to be skipped");
            blocked.Add(right);
            Check(!splitStub.AllPiecesRefused(pending, confirmed, blocked), "a different error on either piece keeps the way");
            blocked.Clear();
            pending.Remove(right);
            Check(!splitStub.AllPiecesRefused(pending, confirmed, blocked), "an applied preview of either piece retains the other for fallback");
            LayerReport skippedSplit = new ImportReport(new[] { serviceReport }).WithRoadsRefused(servicePlan,
                splitStub.Pieces.Select(p => new RoadRefusal(p, "short driveway refused in every shape"))).Layers.Single();
            Check(skippedSplit.Entries.Single(e => e.Feature == stub.Feature).Outcome == Outcome.Skipped,
                "omitting both pieces reports one skipped source way");

            var deck = FoldRepairTests.S("deck", "deck", wide.PrefabId, "deck:a", "deck:b", 0, -60, 0, 60);
            deck.Level = 1;
            deck.StartHeightMetres = 10;
            deck.EndHeightMetres = 20;
            deck.EndElevationMetres = 10;
            var under = FoldRepairTests.S("under", "under", narrow.PrefabId, "under:a", "under:b", -60, 0, 60, 0);
            var dry = new WaterPlan(20, 200, new bool[400], Array.Empty<WaterBody>());
            var gradePlan = WithGround(dry);
            var raised = Grades(gradePlan, deck, under).First(c => c.Kind == "steeper grade");
            Check(raised.Parts[0].EndHeightMetres > 17 && raised.Parts[0].StartHeightMetres == 10 && raised.Parts[1].EndHeightMetres == 20,
                "a steeper grade raises the join and retains both ends");
            deck.StartHeightMetres = deck.EndHeightMetres = 15.2;
            var lowered = Grades(gradePlan, under, deck).First(c => c.Kind == "cutting");
            Check(lowered.Parts[0].EndHeightMetres < 8.2 && lowered.Parts[0].StartHeightMetres == 10 && lowered.Parts[1].EndHeightMetres == 10,
                "a dry cutting lowers the join and retains both ends");
            var depths = new float[400];
            var surfaces = Enumerable.Repeat(float.NaN, 400).ToArray();
            depths[210] = 0.5f;
            surfaces[210] = 10.5f;
            var wetPlan = WithGround(new WaterPlan(20, 200, new bool[400], Array.Empty<WaterBody>(), depths, surfaces));
            Check(!Grades(wetPlan, under, deck).Any(c => c.Kind == "cutting"), "the cutting avoids water");
            var bank = wetPlan.CensusCandidates(new[] { new RoadCensusRequest(under, false, null) }, Array.Empty<RoadSubmission>())
                .First(c => c.Kind == "embankment");
            Check(bank.Parts[0].EndHeightMetres > 11.3 && bank.Parts[0].EndHeightMetres == bank.Parts[1].StartHeightMetres,
                "an embankment provides freeboard and a shared join");

            const string header = "piece_id\tsource_way\tphase\tcandidate_kind\tfirst_pass_cause\tosm_class\tchange\tchange_m\tpart_count\tverdict\n";
            string summary = Summarize(header +
                "p1\tway:1\tground\toriginal\tInvalidShape, InWater\tprimary\tunchanged\t0\t1\tInvalidShape\n" +
                "p1\tway:1\tground\tnarrower\tInvalidShape, InWater\tprimary\tnarrowed\t2\t1\taccepted\n" +
                "p1\tway:1\tground\teased one end\tInvalidShape, InWater\tprimary\teased\t0.4\t1\taccepted\n" +
                "p2\tway:2\tground\toriginal\tInWater\tservice\tunchanged\t0\t1\tInWater\n" +
                "p3\tway:3\tground\toriginal\tInvalidShape\tprimary\tunchanged\t0\t1\taccepted\n");
            Check(summary.Contains("original\t1/3\t33.3%") && summary.Contains("InvalidShape\t3/4\t75.0%")
                && summary.Contains("InWater\t2/4\t50.0%") && summary.Contains("primary\t3/4\t75.0%"), "summary reports rates by kind, each cause and class");
            Check(summary.Contains("p1\teased one end\t0.4 m\teased") && summary.Contains("p3\toriginal\t0 m"), "summary picks the smallest change, including accepted solo originals");
            Check(summary.Contains("p2\tnone") && summary.Contains("Pieces accepting nothing: 1/3"), "summary includes pieces with no acceptance");
            Check(Summarize(header).Contains("Pieces accepting nothing: 0/0"), "empty phase reports summarize");
            try { Summarize(header + "bad\trow"); Check(false, "malformed rows are rejected"); }
            catch (FormatException) { checks++; }

            Console.WriteLine("Road census tests: PASS (" + checks + " checks)");
            return checks;

            RoadsPlan WithGround(WaterPlan water)
            {
                var result = new RoadsPlan(new[] { deck, under });
                result.AlternativePlanner = new RoadAlternativePlanner(result, catalogue, _ => Array.Empty<RoadType>(),
                    _ => false, water, 200, (_, _) => 10);
                return result;
            }

            static System.Collections.Generic.IReadOnlyList<RoadCensusCandidate> Grades(RoadsPlan roads, RoadSubmission original, RoadSubmission placed) =>
                roads.CensusCandidates(new[] { new RoadCensusRequest(original, true, null) }, new[] { placed });

            static string Summarize(string tsv)
            {
                using var text = new StringWriter();
                CensusSummary.Write(new StringReader(tsv), text);
                return text.ToString();
            }

            void Check(bool condition, string what)
            {
                if (!condition) throw new Exception("Road census: " + what);
                checks++;
            }
        }
    }
}
